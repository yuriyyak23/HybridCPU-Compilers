#!/bin/bash
set +e
HBROOT='/mnt/c/Users/Yuriy/Desktop/HybridCPU Compilers/Compilers/HybridCPU_Compiler/HardwareBridge'
RUN="$HBROOT/artifacts/r1-01-toy-20261207/run-019"
bwrap --unshare-net --unshare-pid --ro-bind / / --tmpfs /tmp --proc /proc --dev /dev --bind "$RUN" "$RUN" --setenv DOTNET_ROOT /home/yuriy/cw-r1-01-tools/dotnet-11.0.100-materialized --setenv PATH /home/yuriy/cw-r1-01-tools/dotnet-11.0.100-materialized:/home/yuriy/cw-r1-01-tools/strace-root/usr/bin:/usr/bin:/bin --setenv DOTNET_CLI_HOME /tmp/dotnet-home --setenv HB_CSC_RECEIPTS_DIR "$RUN/receipts-attempt-03" python3 "$HBROOT/HWIR/EvaluatedProjectGraph/TaskTimeObserver/run_fixture.py"
rc=$?
printf 'fixture_exit=%s\n' "$rc"
exit "$rc"

