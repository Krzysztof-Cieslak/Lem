# lem.env.docker

The bundled environment provider for Docker containers (spec §9, T216c). Each environment is a
container from the spec's image, named after the environment (`lem-env-<id>`) and labelled with its
lease, so creating is idempotent and `List` finds the containers after a restart. The container idles
(`sleep infinity` by default) while the host uploads envd into it (the static Linux build, T216b) and
starts it with `docker exec -i`: transport `piped` only. Module spec:
[docs/modules/environments.md](../../docs/modules/environments.md); the bootstrap's findings:
[docs/spikes/envd-bootstrap.md](../../docs/spikes/envd-bootstrap.md).

A native extension: its manifest declares one contribution, the provider `docker`
(`EnvProviders.contributionType`, privileged), and its activation provides `EnvDocker.provider`. Like
every package here it references `src/Lem.Sdk` and nothing else: it runs the host's `docker` client
through the `IProviderEnv` the host hands it.

| File | Contents |
|---|---|
| `EnvDocker.fs` | The provider (caps, `config`, `Create`, `Platform`, `Exec`, `Upload`, `Destroy`, `List`), the manifest and the extension |

```json
{ "environments": {
    "box":  { "provider": "docker", "config": { "image": "node:22" },
              "workspace": { "source": "existing", "path": "/app" } },
    "repo": { "provider": "docker", "config": { "image": "buildpack-deps:bookworm", "user": "1000:1000" },
              "workspace": { "source": "mount", "path": "~/src/app" } } } }
```

- **`config`**: `image` (required; pulled when missing), `user` (`docker run --user`; default the
  image's), `idle` (what the container runs, in place of the image's entrypoint; default
  `["sleep", "infinity"]`). Unknown settings are refused.
- **Workspaces**: `existing` is a directory of the image (absolute), gone with the container;
  `mount` is a host directory mounted at the same path (not from Windows hosts yet), which stays.
- **Where things go in the container**: `/opt/lem` is the product's data directory there: envd in
  `envd/<version>/lem` (owned by root), each environment's home in `environments/<id>` (owned by the
  container's user).
- **What the image needs**: Linux on x64 or arm64, `/bin/sh` and the idle program. Images without a
  shell, volumes, networks and resource limits come with T502.
- **Variables**: commands in the container get the image's variables and what envd passes; the
  host's never reach it (the `docker` client runs with them, for `DOCKER_HOST` and its config).
