#!/bin/sh
# Runs a large benchmark in batches of tasks, so the disk holds one batch's images at a time.
#
#   evals/harbor/batch.sh <tb2|swe> <all|subset> <tasks per batch> [harbor run options...]
#
#   evals/harbor/batch.sh tb2 all 6 -k 5 -n 3      # Terminal-Bench 2.0, 5 attempts, 6 tasks a batch
#   evals/harbor/batch.sh swe all 20 -k 3 -n 4     # SWE-bench Verified, 3 attempts
#
# Each batch is a Harbor job of its own (<bench>-<subset>-<start>-batch-NNN), run by run.sh, which
# archives it when it ends. After a batch, the suite's Docker images are removed (tb2: alexgshaw/*,
# swe: swebench/* and the hb__ images Harbor builds from them; LEM_EVAL_IMAGES overrides the pattern)
# and the build cache is cut to 4 GB. Other images are left alone, so two suites can run at once.
#
# Resumable: LEM_EVAL_RUN=<bench>-<subset>-<start> (printed at the start) runs the batches not yet
# done again from the same split.
set -eu

here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)

[ $# -ge 3 ] || { sed -n '2,14p' "$0" >&2; exit 2; }
bench=$1
subset=$2
size=$3
shift 3

case $bench in
  tb2) images=${LEM_EVAL_IMAGES:-'^alexgshaw/'} ;;
  swe) images=${LEM_EVAL_IMAGES:-'^(swebench/|hb__)'} ;;
  *) echo "unknown benchmark $bench: tb2 or swe" >&2; exit 2 ;;
esac

list="$here/subsets/$subset-$bench.txt"
[ -f "$list" ] || { echo "no subset $list" >&2; exit 2; }
jobs=${LEM_EVAL_JOBS:-$repo/evals/harbor/jobs}
run=${LEM_EVAL_RUN:-$bench-$subset-$(date -u +%Y%m%dT%H%M%SZ)}
batches="$jobs/$run.batches"
echo "run $run: batches in $batches" >&2

if [ ! -d "$batches" ]; then
  mkdir -p "$batches"
  split -l "$size" -d -a 3 "$list" "$batches/batch-"
fi

failed=0
for batch in "$batches"/batch-[0-9][0-9][0-9]; do
  [ -f "$batch.done" ] && continue
  name="$run-$(basename "$batch")"
  echo "$(date -u +%H:%M:%S) $name: $(wc -l < "$batch") tasks" >&2
  if LEM_EVAL_JOB="$name" LEM_EVAL_JOBS="$jobs" "$here/run.sh" "$bench" "$batch" "$@"; then
    touch "$batch.done"
  else
    echo "$name failed (exit $?); its trials so far are archived; rerun with LEM_EVAL_RUN=$run" >&2
    failed=1
  fi
  # Only images no container uses: the other suite's running trials keep theirs.
  docker images --format '{{.Repository}}:{{.Tag}}' | grep -E "$images" | xargs -r docker rmi >/dev/null 2>&1 || true
  docker builder prune -f --max-used-space 4gb >/dev/null 2>&1 || true
  df -h / | tail -1 >&2
done
exit $failed
