#!/bin/sh
# Runs lem on a Harbor benchmark: the whole dataset or a fixed subset (evals/harbor/subsets).
#
#   evals/harbor/run.sh <tb2|swe> <all|subset|task-list file> [harbor run options...]
#
#   evals/harbor/run.sh tb2 pilot             # 10 Terminal-Bench 2.0 tasks
#   evals/harbor/run.sh swe dev -k 3          # 50 SWE-bench Verified tasks, 3 attempts each
#   evals/harbor/run.sh tb2 all -k 5 -n 4     # the full dataset, 5 attempts, 4 at a time
#
# Needs ANTHROPIC_API_KEY (eval runs use API keys only, spec section 10.4), Docker, Harbor
# (`uv tool install harbor`) and a linux-x64 build (dotnet publish src/Lem.Cli -c Release -r
# linux-x64; LEM_EVAL_BINARY names another). The model is LEM_EVAL_MODEL (default anthropic/claude-opus-5-5);
# jobs go to LEM_EVAL_JOBS (default evals/harbor/jobs, git-ignored). When the job ends, its trials are
# imported into the archive (evals/harbor/archive.ts; LEM_EVAL_ARCHIVE, default ~/.local/share/lem-evals).
set -eu

here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)

[ $# -ge 2 ] || { sed -n '2,14p' "$0" >&2; exit 2; }
bench=$1
subset=$2
shift 2

case $bench in
  tb2) dataset=terminal-bench/terminal-bench-2 ;;
  swe) dataset=swe-bench/swe-bench-verified ;;
  *) echo "unknown benchmark $bench: tb2 or swe" >&2; exit 2 ;;
esac

jobs=${LEM_EVAL_JOBS:-$repo/evals/harbor/jobs}
label=$(basename "$subset" .txt)
job=${LEM_EVAL_JOB:-$bench-$label-$(date -u +%Y%m%dT%H%M%SZ)}
set -- -d "$dataset" -a evals.harbor.lem_agent:Lem -m "${LEM_EVAL_MODEL:-anthropic/claude-opus-5-5}" \
  -o "$jobs" --job-name "$job" "$@"
if [ "$subset" != all ]; then
  list="$here/subsets/$subset-$bench.txt"
  [ -f "$subset" ] && list=$(cd "$(dirname "$subset")" && pwd)/$(basename "$subset")
  [ -f "$list" ] || { echo "no subset $list" >&2; exit 2; }
  for task in $(cat "$list"); do set -- "$@" -i "$task"; done
fi

cd "$repo"
status=0
PYTHONPATH="$repo${PYTHONPATH:+:$PYTHONPATH}" harbor run "$@" || status=$?
if [ -d "$jobs/$job" ]; then bun "$here/archive.ts" "$jobs/$job" || echo "archiving $jobs/$job failed: run bun evals/harbor/archive.ts $jobs/$job" >&2; fi
exit $status
