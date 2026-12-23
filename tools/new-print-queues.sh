#!/usr/bin/env bash
# Two CUPS queues for the print tests on a disposable GitHub runner. No printer is involved: "RptStudioQueue" writes
# its pages to a file, and "RptStudioPaused" and "RptStudioHeld" never print. Never run it on a shared computer.
set -euo pipefail
[[ ${RUNNER_ENVIRONMENT:-} == github-hosted ]] || { echo 'This needs a disposable GitHub-hosted runner.' >&2; exit 1; }
sudo apt-get update -q > /dev/null
sudo DEBIAN_FRONTEND=noninteractive apt-get install -y -q --no-install-recommends cups cups-client cups-filters > /dev/null
echo 'FileDevice Yes' | sudo tee -a /etc/cups/cups-files.conf > /dev/null
sudo systemctl restart cups
output=/tmp/rptstudio-queue.pdf
sudo touch "$output"; sudo chmod 666 "$output"
driver=$(lpinfo -m | grep -m 1 -i 'Generic-PDF_Printer' | cut -d ' ' -f 1)
for queue in RptStudioQueue RptStudioPaused RptStudioHeld; do sudo lpadmin -p "$queue" -E -v "file:$output" -m "$driver"; done
sudo cupsdisable RptStudioPaused
sudo lpadmin -p RptStudioHeld -o job-hold-until-default=indefinite
sudo lpadmin -d RptStudioQueue
{ echo "RPTSTUDIO_TEST_QUEUE=RptStudioQueue"; echo "RPTSTUDIO_TEST_QUEUE_PAUSED=RptStudioPaused"
  echo "RPTSTUDIO_TEST_QUEUE_HELD=RptStudioHeld"; echo "RPTSTUDIO_TEST_QUEUE_FILE=$output"; } >> "$GITHUB_ENV"
dpkg-query -W cups cups-filters
