#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
bash KennDev.Mac/prepare.sh
bash KennDev.Mac/package.sh
