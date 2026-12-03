"""lem as a Harbor agent: SWE-bench Verified and Terminal-Bench 2.0 on lem's headless run.

Harbor (https://harborframework.com) runs each task in its own container, gives this agent the
task's instruction, then runs the task's verifier. This agent uploads a published Linux build of lem
into the container and runs one turn headless there (`lem run -p ... --json`, spec section 19.5,
docs/modules/host.md), on the local environment in the task's working directory. The container is
the sandbox, so lem's own stays off (its default) and approvals are yolo: nobody is at a terminal. The
run gets `--time-limit` (T155): the task's agent timeout less a margin, so the model knows the limit and
the turn ends on its own before Harbor kills it.

Harbor also has a built-in agent named `lem`: that is Vercel's lem, a different product with the same
name. This one is loaded by import path, and its version (`0.0.0+<commit>`) tells the two apart in
results. Run it with:

    harbor run -d terminal-bench/terminal-bench-2 -m anthropic/claude-opus-5-5 \
        --agent-import-path evals.harbor.lem_agent:Lem

What each trial keeps under its agent logs (`<job>/<trial>/agent/`):

- `lem-home/`: lem's data directory (LEM_HOME), with the event store `state/events.db` that
  `bun scripts/cells.ts --data <it>` reads like a dogfooding session; its runtimes and environments
  live outside the logs (`/tmp/lem-cache`), so Bun is not copied out with every trial.
- `lem.json`: the run's result object (`{"session", "turn", "ending", "questions"}`).
- `lem.log`: the activity lem prints on standard error.
- `lem-exit-code`: 0 done, 3 needs input, 1 failed (host.md, exit codes).
- `lem-profile.txt`: the defaults in force (`lem variants explain`); the session's first event binds
  the profile id with the selections the run made.

Tokens and cost come from the event store: each model reply's `used` (lem's own price).
"""

import json
import math
import os
import re
import shlex
import sqlite3
import tomllib
from pathlib import Path
from typing import Any, override

from pydantic import Field

from harbor.agents.agent_auth_resolution import (
    ModelConnectionSpec,
    ProviderAccess,
    require_api_key_for_default_endpoint,
)
from harbor.agents.installed.base import BaseInstalledAgent, with_prompt_template
from harbor.agents.options import InstalledAgentOptions
from harbor.environments.base import BaseEnvironment
from harbor.models.agent.context import AgentContext
from harbor.models.model_api_format import ModelApiFormat

_REPO = Path(__file__).resolve().parents[2]


def _product() -> str:
    """The product name: the naming constant in Directory.Build.props (the binary's name, and the
    prefix of its variables)."""
    props = (_REPO / "Directory.Build.props").read_text()
    match = re.search(r"<LemProductName>([^<]+)</LemProductName>", props)
    if not match:
        raise RuntimeError("Directory.Build.props has no LemProductName")
    return match.group(1)


_PRODUCT = _product()
_HOME_VARIABLE = f"{_PRODUCT.upper()}_HOME"
_DEFAULT_BINARY = _REPO / "artifacts" / "publish" / "Lem.Cli" / "release_linux-x64" / _PRODUCT

_REMOTE_BINARY = f"/installed-agent/{_PRODUCT}/{_PRODUCT}"
_LOGS = "/logs/agent"
_HOME = f"{_LOGS}/lem-home"
_CACHE = "/tmp/lem-cache"


class LemOptions(InstalledAgentOptions):
    binary: str | None = Field(
        default=None,
        description="Host path of the linux-x64 lem binary (default: LEM_EVAL_BINARY, else the repo's publish output).",
    )
    variants: str | None = Field(
        default=None,
        description="Extra `slot=value` selections, comma-separated (default: none, the current defaults).",
    )
    time_limit: int | None = Field(
        default=None,
        description=(
            "Seconds for `lem run --time-limit` (default: the task's agent timeout from its task.toml, less "
            "max(120, a tenth); 0: none). Set it when Harbor's timeout differs from the task's "
            "(--agent-timeout, a timeout multiplier)."
        ),
    )


class Lem(BaseInstalledAgent):
    """lem's headless run (`lem run -p`) in the task's container."""

    MODEL_CONNECTION = ModelConnectionSpec(
        default_provider="anthropic",
        agent_provider_access=ProviderAccess(api_key_candidate_names=["ANTHROPIC_API_KEY"]),
        api_key_destination_names={"default": "ANTHROPIC_API_KEY"},
        supported_api_formats=[ModelApiFormat.ANTHROPIC_MESSAGES],
        default_api_format_by_provider={"default": ModelApiFormat.ANTHROPIC_MESSAGES},
    )

    options_model = LemOptions
    options: LemOptions

    @classmethod
    @override
    def check_model_credentials(cls, connection, *, kwargs, env, explicit_env=None):
        require_api_key_for_default_endpoint(connection, cls.name())

    @staticmethod
    @override
    def name() -> str:
        return _PRODUCT

    @override
    def get_version_command(self) -> str | None:
        return f"{_HOME_VARIABLE}={_CACHE}/version-home {_REMOTE_BINARY} --version"

    def _binary(self) -> Path:
        path = Path(self.options.binary or os.environ.get("LEM_EVAL_BINARY") or _DEFAULT_BINARY)
        if not path.is_file():
            raise RuntimeError(
                f"no {_PRODUCT} binary at {path}: publish one (dotnet publish src/Lem.Cli -c Release -r linux-x64) "
                "or pass --ak binary=<path>"
            )
        return path

    def _lem_model(self) -> str:
        if not self.model_name:
            raise ValueError("a model is required, e.g. -m anthropic/claude-opus-5-5")
        return self.model_name if "/" in self.model_name else f"anthropic/{self.model_name}"

    def _variant_flags(self) -> str:
        # The container is the sandbox and nobody is at a terminal: yolo approvals (host.md,
        # "Running unattended"). Everything else stays at its default unless asked for.
        selections = ["codeact.grants.mode=yolo"]
        if self.options.variants:
            selections += [s.strip() for s in self.options.variants.split(",") if s.strip()]
        return " ".join(f"--variant {shlex.quote(s)}" for s in selections)

    def _time_limit(self, environment: BaseEnvironment) -> int | None:
        if self.options.time_limit is not None:
            return self.options.time_limit if self.options.time_limit > 0 else None
        environment_dir = getattr(environment, "environment_dir", None)
        if environment_dir is None:
            return None
        return task_time_limit(Path(environment_dir).parent / "task.toml")

    @override
    async def install(self, environment: BaseEnvironment) -> None:
        # lem speaks HTTPS itself (the model's API, Bun's download): images installed with
        # --no-install-recommends may have no CA certificates.
        await self.ensure_system_dependencies(environment, ("ca_certificates",))
        await self.exec_as_root(environment, command=f"mkdir -p {Path(_REMOTE_BINARY).parent}")
        await environment.upload_file(self._binary(), _REMOTE_BINARY)
        self._version = build_version()
        # Fails here, not mid-run, where the image's C library is older than the binary needs.
        await self.exec_as_root(
            environment,
            command=f"chmod 755 {_REMOTE_BINARY} && {_HOME_VARIABLE}=/tmp/lem-probe {_REMOTE_BINARY} --version",
        )

    @override
    async def configure(self, environment: BaseEnvironment) -> None:
        # The data directory lives in the bind-mounted logs, so it survives an agent timeout;
        # runtimes (Bun) and environments stay in the container.
        await self.exec_as_agent(
            environment,
            command=(
                f"mkdir -p {_HOME} {_CACHE}/runtimes {_CACHE}/environments && "
                f"ln -sfn {_CACHE}/runtimes {_HOME}/runtimes && "
                f"ln -sfn {_CACHE}/environments {_HOME}/environments"
            ),
        )

    @override
    @with_prompt_template
    async def run(self, instruction: str, environment: BaseEnvironment, context: AgentContext) -> None:
        access = self.model_connection
        env: dict[str, str] = {_HOME_VARIABLE: _HOME, "LEM_EVAL_INSTRUCTION": instruction}
        if access.api_key:
            env["ANTHROPIC_API_KEY"] = access.api_key
        model = shlex.quote(self._lem_model())
        variants = self._variant_flags()
        limit = self._time_limit(environment)
        time_limit = f" --time-limit {limit}" if limit else ""
        await self.exec_as_agent(
            environment,
            command=(
                f"{_REMOTE_BINARY} variants explain > {_LOGS}/lem-profile.txt 2>&1 || true; "
                f'{_REMOTE_BINARY} run -p "$LEM_EVAL_INSTRUCTION" --json --model {model} {variants}{time_limit} '
                f"> {_LOGS}/lem.json 2> {_LOGS}/lem.log; "
                f"echo $? > {_LOGS}/lem-exit-code; true"
            ),
            env=env,
        )

    @override
    def populate_context_post_run(self, context: AgentContext) -> None:
        # How the turn ended (a refusal, a failure, a question) goes with the trial's metadata, so
        # Harbor's results tell a task the model refused from one it failed.
        outcome = read_outcome(self.logs_dir / "lem.json")
        if outcome is not None:
            context.metadata = {**(context.metadata or {}), "ending": outcome.get("ending")}
        spend = read_spend(self.logs_dir / "lem-home")
        if spend is None:
            return
        context.n_input_tokens = spend["input"]
        context.n_cache_tokens = spend["cacheRead"]
        context.n_output_tokens = spend["output"]
        context.cost_usd = spend["cost"]
        context.metadata = {**(context.metadata or {}), "lem": spend}


def build_version() -> str:
    """lem's version with the commit it was built from (`+dirty` for uncommitted changes to what it is built from), as far as
    the repo can tell: the binary itself says 0.0.0."""
    import subprocess

    def git(*args: str) -> str:
        return subprocess.run(["git", *args], cwd=_REPO, capture_output=True, text=True).stdout.strip()

    sha = git("rev-parse", "--short", "HEAD")
    # Only what the binary is built from: notes, plans and eval files do not change it.
    inputs = ["src", "extensions", "native", "packages", "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "global.json", "nuget.config"]
    dirty = "+dirty" if git("status", "--porcelain", "--untracked-files=no", "--", *inputs) else ""
    return f"0.0.0+{sha}{dirty}" if sha else "0.0.0"


def task_time_limit(task_toml: Path) -> int | None:
    """The seconds `lem run` may take (`--time-limit`, T155): the task's agent timeout (`[agent]
    timeout_sec` in its task.toml) less a margin of max(120, a tenth of it), so lem ends on its own
    before Harbor kills it (the model call that began before the limit, and a cell's own time, can
    run past it). `None` when the task does not say, or no time is left after the margin."""
    try:
        with task_toml.open("rb") as file:
            timeout = float(tomllib.load(file)["agent"]["timeout_sec"])
    except (OSError, ValueError, KeyError, TypeError):
        return None
    if not math.isfinite(timeout):
        return None
    limit = int(timeout - max(120.0, timeout / 10))
    return limit if limit > 0 else None


def read_outcome(path: Path) -> dict[str, Any] | None:
    """The run's result object (`lem run --json`), if it wrote one."""
    try:
        value = json.loads(path.read_text())
    except (OSError, ValueError):
        return None
    return value if isinstance(value, dict) else None


def read_spend(home: Path) -> dict[str, Any] | None:
    """What a data directory's model replies used and cost, summed over its sessions' context logs
    (as scripts/cells.ts reads them)."""
    db = home / "state" / "events.db"
    if not db.is_file():
        return None
    spend: dict[str, Any] = {"calls": 0, "cost": 0.0, "input": 0, "cacheRead": 0, "cacheWrite": 0, "output": 0, "models": []}
    models: set[str] = set()
    with sqlite3.connect(db) as conn:
        rows = conn.execute(
            "SELECT e.data FROM events e JOIN streams s ON s.id = e.stream "
            "WHERE s.name LIKE 'context/%' ORDER BY e.stream, e.seq"
        )
        for (data,) in rows:
            try:
                event = json.loads(data)
            except (TypeError, ValueError):
                continue
            if not isinstance(event, dict) or event.get("kind") != "replied":
                continue
            used = event.get("used") or {}
            tokens = used.get("tokens") or {}
            spend["calls"] += 1
            spend["cost"] += float(used.get("cost") or 0)
            for field in ("input", "cacheRead", "cacheWrite", "output"):
                spend[field] += int(tokens.get(field) or 0)
            if used.get("model"):
                models.add(str(used["model"]))
    spend["models"] = sorted(models)
    return spend
