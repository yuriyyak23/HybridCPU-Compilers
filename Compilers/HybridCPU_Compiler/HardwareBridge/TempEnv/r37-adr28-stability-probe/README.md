# R37 · ADR-0028 disposable stability probe

**Disposition:** DiagnosticOnly/NotAdmitted

This isolated .NET 11 console probe tests three Windows file/path cases without changing HardwareBridge production code:

1. A pre-existing ReadWrite writer prevents a later strict Read/FileShare.Read open (IOException).
2. With permissive FileShare.ReadWrite, a pre-existing writer mutates bytes and restores the original content. The path hash before and after is identical, while a child process opening that exact path between the two states observes the mutated SHA and then the original SHA.
3. A child process reads a file through a directory junction and remains alive while the parent retargets the junction. The same child then opens the same normalized path again before exit. Its held parent handle remains on target A, while its second path open resolves target B. The success record includes child exit code 0.
4. The simulated retarget-refusal scenario exercises watcher cancellation. After the first child read, the parent sends cancel, closes stdin, waits for exit, and requires child exit code 2. All task setup after child launch is inside the protected try/finally. The finally block applies the same cancellation/close/wait sequence on setup failure, JSON timeout, or any exception, then kills the child if it does not exit within 20 seconds.

The child uses FileShare.ReadWrite deliberately for these permissive diagnostic opens. This does not claim that Roslyn Csc uses the same share mode. The test demonstrates a path-resolution and intermediate-byte hazard; it does not prove a stability mechanism through an actual Csc child exit, capture analyzer-config operands, or observe compiler consumption. Junction creation succeeded on the recorded host; the runner reports SKIP and a reason if junction creation is unavailable. No Csc or production writer/host is launched.

## Reproduction

Run from this directory. The repository Directory.Build.props honors the isolated ArtifactsPath; all restore/build outputs stay inside this probe directory.

    $probe = (Get-Location).Path
    $artifacts = Join-Path $probe 'artifacts'
    dotnet restore "$probe\r37-adr28-stability-probe.csproj" "-p:ArtifactsPath=$artifacts"
    dotnet build "$probe\r37-adr28-stability-probe.csproj" -c Release --no-restore "-p:ArtifactsPath=$artifacts"
    dotnet run --project "$probe\r37-adr28-stability-probe.csproj" -c Release --no-build --no-restore "-p:ArtifactsPath=$artifacts"

Restore, build, and the normal run exited 0/0/0 on Windows 10.0.26300.0, SDK 11.0.101; build reported zero warnings and zero errors. The normal run contains four PASS checks and child exit code 0. Output is retained in restore.log, build.log, and run.log.

The cancellation branch was separately exercised with this command:

    dotnet run --project "$probe\r37-adr28-stability-probe.csproj" -c Release --no-build --no-restore "-p:ArtifactsPath=$artifacts" -- --simulate-junction-retarget-failure

The simulated scenario exited 0 and recorded the path-re-resolution check as SKIP with reason marked simulated and validated childCancelExitCode 2. Its output is retained in run-skip.log.

## Pins

| File | Bytes | SHA-256 |
|---|---:|---|
| global.json | 105 | 69D9658AA917DC1CDD909D0F192FDC3EB410C501C8ED1D28052DB05E7CCD06E4 |
| r37-adr28-stability-probe.csproj | 333 | B15DB09E6BC2851CB902C3F06A94525223EC6831729D5150E3F6D256189BC4C8 |
| Program.cs | 17,890 | D497CAE1E7303D4569BF80825C09BD6ED8317F023B989642C5C591097366BE98 |
| restore.log | 163 | 661ADE438B6FA49617BBFC7234920E24E01CC439051C292BC4C4F27E1E32D4D2 |
| build.log | 375 | 330AD9ECACBCE486DF63A1FC3F1B02AA175E7E705AD8D64F7D44979006105985 |
| run.log | 2,702 | 5036C6241551075AEDCF793A22BF2289899C5D0FBCABC79635ADB88F5DF671FE |
| run-skip.log | 1,918 | 2B26496E03D0318264AC810E219B927F7BC5F7F562E1BA23B99A12FB1DECF69D |
| artifacts/bin/r37-adr28-stability-probe/r37-adr28-stability-probe.dll | 38,912 | DB6CC427BD11859F5D16D23220FD2F5DEA53E1063D41AAACD9E8E1229155D4FF |
| artifacts/obj/r37-adr28-stability-probe/project.assets.json | 24,441 | 003ED18FCE4A5CAA386E31572D0C48F924EAEF065063F5AC63F694254DBD01E9 |

Observed hashes in run.log:

- Mutation input before and after restore: 8776badb98b30f63a2db4e10050e67068bc4886d649b54676adb2b4f64f79246.
- Intermediate mutated bytes: a759dc7e94d8baee6337b7264f997404b0b33ab5047aa1852bcb12e5e7e1b10b.
- Junction target A: 83ecc8800e2c50bc9bacd3a5651f635eaa6ce78c503763dafd1306e04d509fd8.
- Junction target B: cac3f780b114fecd6b439f493b7cd21f3589a239d55100ba860beab0b31c9e43.

This diagnostic does not change ADR-0028's pending owner decisions. Production capture writer/host remains NotRun; actual Csc consumption remains NotEstablished.
