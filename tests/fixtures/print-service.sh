#!/bin/sh
# A print service for the tests. It never prints: each job's arguments and input stay in the folder of this script.
# The tests copy it under the names lp, lpstat, lpoptions and cancel. Its answers follow CUPS 2.4 in the C locale.
# Files that steer it: printers, default, sizes, refuse, slow, paused, cannot-cancel, and states with one line for each
# look at the queue ("<reasons>|<message>", or "gone"). The last line stays.
here=$(cd "$(dirname "$0")" && pwd)
name=$(basename "$0")
printf '%s\n' "$name $*" >> "$here/log"
case $name in
  lp)
    if [ -e "$here/refuse" ]; then cat "$here/refuse" >&2; exit 1; fi
    number=$(($(cat "$here/jobs" 2>/dev/null || echo 0) + 1))
    echo "$number" > "$here/jobs"
    printf '%s\n' "$@" > "$here/job-$number.arguments"
    cat > "$here/job-$number.pdf"
    if [ -e "$here/slow" ]; then sleep 1; fi
    while [ "$1" != -d ]; do shift; done
    echo "$2" > "$here/queue"
    echo "request id is $2-$number (0 file(s))" ;;
  lpstat)
    case $1 in
      -e) cat "$here/printers" 2>/dev/null ;;
      -d) if [ -e "$here/default" ]; then echo "system default destination: $(cat "$here/default")"; else echo 'no system default destination'; fi ;;
      -p) if [ -e "$here/paused" ]; then printf 'printer %s disabled since Wed Dec 23 12:00:00 2026 -\n\tPaused\n' "$2"
          else echo "printer $2 is idle.  enabled since Wed Dec 23 12:00:00 2026"; fi ;;
      -l) state=$(head -n 1 "$here/states")
          if [ "$(wc -l < "$here/states")" -gt 1 ]; then tail -n +2 "$here/states" > "$here/states.next"; mv "$here/states.next" "$here/states"; fi
          printf '%-23s tester 1024   Wed Dec 23 11:00:00 2026\n\tAlerts: job-completed-successfully\n\tqueued for %s\n' "$5-999" "$5"
          if [ "$state" != gone ]; then
            printf '%-23s tester 1024   Wed Dec 23 12:00:00 2026\n' "$5-$(cat "$here/jobs")"
            if [ -n "${state#*|}" ]; then printf '\tStatus: %s\n' "${state#*|}"; fi
            printf '\tAlerts: %s\n\tqueued for %s\n' "${state%%|*}" "$5"
          fi ;;
    esac ;;
  lpoptions)
    if [ -e "$here/sizes" ]; then echo "PageSize/Page Size: $(cat "$here/sizes")"; fi
    echo 'Duplex/2-Sided Printing: *None DuplexNoTumble DuplexTumble' ;;
  cancel)
    if [ -e "$here/cannot-cancel" ]; then echo 'cancel: cancel-job failed: Forbidden' >&2; exit 1; fi
    echo 'job-canceled-by-user|' > "$here/states" ;;
esac
