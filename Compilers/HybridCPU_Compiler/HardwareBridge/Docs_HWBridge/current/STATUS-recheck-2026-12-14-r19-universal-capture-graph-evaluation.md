# HardwareBridge R19 — current universal-capture graph evaluation

Date: 2026-12-14 (Europe/Moscow)

## Revision and verification scope

HardwareBridge HEAD: `b1de8d263fe04317cff838e123f5f05a30863595` (`324234`); SDK `11.0.101`; `global.json` sets `rollForward=disable`. The tracked worktree was clean immediately before this append-only receipt. Six read-only MSBuild evaluations exited `0`; no restore, build, test, source edit, writer, or host execution was performed.

Command form for each row: `dotnet msbuild <project> -nologo -getProperty:TargetFramework,OutputType,EnableDefaultCompileItems -getItem:Compile,ProjectReference,PackageReference`.

| # | Project | TFM / output | Compile / project refs / package refs | Raw log bytes / SHA-256 |
|---|---|---|---|---|
| 1 | `HardwareBridge.Companion.csproj` | `net11.0` / Library | 18 / 3 / 1 | 25,411 / `C5029AA5F0D583349D1B1793D3B28653E1A15E988847549112B2984999F66D21` |
| 2 | `HWIR/EvaluatedProjectGraph/EvaluatedProjectGraph.csproj` | `net11.0` / Exe | 4 / 3 / 1 | 9,333 / `B8E81EDB604BD9A3556438E8C3A56AFAE01D435073128F58EE406F9FC77B92A5` |
| 3 | `HWIR/EvaluatedProjectGraph/TaskTimeObserver/CscLaunchProbe/CscLaunchProbe.csproj` | `net11.0` / Exe | 3 / 0 / 0 | 3,835 / `1B7FE0237EA30EBB9715481E097C5A91F51629E6F42EA1305093E7A615CE40BB` |
| 4 | `HWIR/EvaluatedProjectGraph/TaskTimeObserver/CscAnalyzerCaptureV2/CscAnalyzerCaptureV2.csproj` | `net11.0` / Exe | 2 / 0 / 0 | 2,679 / `F4E0934DE58858D67E36375A8F4D3AB844A4944A17A298768FCECD935256B621` |
| 5 | `HWIR/EvaluatedProjectGraph/TaskTimeObserver/NodeBuildEvidenceV2/Tests/NodeBuildEvidenceV2.Tests.csproj` | `net11.0` / Exe | 2 / 1 / 0 | 3,827 / `5D9CEF61A226492DED9335C57097A10EDAB3CF236BABB2A3732A0038DC1FD28E` |
| 6 | `Tests/CoreHlsRequestV2.ContractTests.csproj` | `net11.0` / Exe | 4 / 0 / 0 | 4,610 / `282D4167A10BFBCCFCF9E099C77FBAF7912318581CFAC079A251F888606015E2` |

Captured raw outputs remain in `TempEnv/r52-universal-capture-graph/graph-01.log` through `graph-06.log`.

## Graph findings and disposition

The evaluations identify separation opportunities without establishing a production host. `EvaluatedProjectGraph` has orchestration-related references but references three observer projects and Roslyn. `CscLaunchProbe` is standalone and observes launch/response and generated-output facts, but not a fresh project-level universal capture of analyzer-config bytes. `CscAnalyzerCaptureV2` is standalone but copies retained capture. `NodeBuildEvidenceV2.Tests` and `CoreHlsRequestV2.ContractTests` are harnesses. The candidate future host boundary is a separate standalone executable under `HWIR/EvaluatedProjectGraph`, outside Companion and strict default routes; this is a design option only.

No exact path/byte stability through actual Csc child exit, production fresh-run request binding, production Csc consumption, or admission follows from MSBuild evaluation. No production code was changed. ADR-0028 remains Proposed/Pending; production writer/host `NotRun`, real production Csc consumption `NotEstablished`, strict `CWHLS1017` and `sdkClosureComplete=false` remain unchanged. M0-Q `Blocked`, M6-Q/M8-Q `NotRun`, qualification `NotEstablished`. Retry after owner decisions by adding the reviewed host as an isolated project, then prove exact consumed-input joins and adversarial path/byte stability through child exit with independent reader verification.
