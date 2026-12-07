#!/bin/bash
set +e
HBROOT='/mnt/c/Users/Yuriy/Desktop/HybridCPU Compilers/Compilers/HybridCPU_Compiler/HardwareBridge'
RUN="$HBROOT/artifacts/r1-01-toy-20261207/run-020/attempt-02"
LOGDIR="$HBROOT/TempEnv/r1-01-toy-run-020-20261207/attempt-02"
TOOLS='/home/yuriy/cw-r1-01-tools/dotnet-11.0.100-materialized'
STRACE='/home/yuriy/cw-r1-01-tools/strace-root/usr/bin/strace'
sha256sum "$TOOLS/dotnet" "$TOOLS/sdk/11.0.100/Roslyn/bincore/csc" "$TOOLS/sdk/11.0.100/Roslyn/bincore/csc.dll" "$TOOLS/packs/Microsoft.NETCore.App.Ref/11.0.0/ref/net11.0/Microsoft.CSharp.dll" "$STRACE" > "$LOGDIR/tool-pins-before.sha256"
bwrap --unshare-net --unshare-pid --ro-bind / / --tmpfs /tmp --proc /proc --dev /dev --bind "$RUN" "$RUN" --bind "$TOOLS" "$TOOLS" --setenv DOTNET_ROOT "$TOOLS" --setenv PATH "$TOOLS:/home/yuriy/cw-r1-01-tools/strace-root/usr/bin:/usr/bin:/bin" --setenv DOTNET_CLI_HOME /tmp/dotnet-home --setenv HB_CSC_RECEIPTS_DIR "$RUN/receipts" python3 "$HBROOT/HWIR/EvaluatedProjectGraph/TaskTimeObserver/run_fixture.py" > "$LOGDIR/stdout.log" 2> "$LOGDIR/stderr.log"
rc=$?
printf '%s\n' "$rc" > "$LOGDIR/fixture-exit-code.txt"
sha256sum "$TOOLS/dotnet" "$TOOLS/sdk/11.0.100/Roslyn/bincore/csc" "$TOOLS/sdk/11.0.100/Roslyn/bincore/csc.dll" "$TOOLS/packs/Microsoft.NETCore.App.Ref/11.0.0/ref/net11.0/Microsoft.CSharp.dll" "$STRACE" > "$LOGDIR/tool-pins-after.sha256"
exit "$rc"