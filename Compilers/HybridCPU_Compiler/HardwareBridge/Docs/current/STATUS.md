# Состояние HardwareBridge

Production capture проходит через CSharpCapture/CoreHlsCaptureEngineV1 и SourceSnapshot/CoreHlsSdkProjectCaptureAdapterV1.

- AdaptAndPin закрепляет неизменяемые compiler inputs, копирует и хеширует запрос порциями с проверкой отмены.
- CoreHlsSnapshotStoreV1 повторно использует JsonElement графа по CompilerGraphSha256 между активными leases. Root, intent, target, Companion и evidence остаются собственными для каждого run.
- Квота резервируется до commit. Release отзывает lease, активные читатели удерживают память до завершения. Учёт памяти консервативен на каждый run.
- CoreHlsCompilationSnapshotV1.CreateRequest формирует новые запросы для roots из закреплённого snapshot.

Capture production и четыре contract test файла прошли выборочную компиляцию Roslyn в памяти. Это не подтверждает полный SDK build или выполнение contract hosts.

Квалифицированный Linux generator-observe для Actual8080 ADC требует закреплённых runtime, входов и подписанного manifest/attestation. Найденные DiagnosticOnly/NotAdmitted observations эту границу не закрывают.

## 2026-12-17 · AD-06/07, DEV-06/07/15/20, R4-F26.a

SDK 11.0.101, capture v1–v11, request v2–v17, binding receipt v1. HB проверяет digest подписанного manifest для capture. Доверенная подпись и срок действия остаются в Core. Для v10/v11 без генераторов исключена ложная маркировка generatedSources. Изменившиеся graph/snapshot pins требуют повторной привязки.

Локальный Core CSharpHlsRequestReaderV2.Read принял синтетические HBROOT/TempEnv/HB-AD06-request-v2-sdk11.0.101-graph.json и HB-AD06-request-v10-new.json с CWHLS0000. До исправления v10 получен CWHLS1017. Неверный SHA и неизвестная версия дали CWHLS1001 и CWHLS1002.

Reopen публикует manifest и request через журнал под блокировкой проекта. Добавлены RenewLease и чтение stage по project pins. Проверены синтетические shared DAG, GC, ротация первого сегмента и reopen с изолированными путями машинного якоря в памяти. Локальный WorkspaceAuthorityChecks прошёл после включения сверки цепочки журнала при запуске.

Roslyn в памяти с net11.0 ref pack 11.0.1 скомпилировал CSharpCapture, WorkspaceAuthority, CscLaunchProbe и CoreHlsRequestV2.ContractTests. Запуск dotnet и git блокируется Win32 error 8. Полная SDK сборка, свежий Csc и независимое развёртывание не подтверждены. CandidateOnly / NotAdmitted.
## 2026-12-17 · AD-06/07 · локальная остановка

Исходный master по локальному ref a37084deb989fdb0cf8017eff917c2f1bc665fa4. Полный git diff не получен. До изменений SHA-256 (префиксы) CoreCSharpHlsRequestV2 D432993101CD, CoreHlsSdkProjectCaptureAdapterV1 B4302FC2BBF6, CoreHlsCaptureEngineV1 8A4F1D1CA8BD, RemoteWorkspaceAuthority 12704863067A, AuthorityStore 9DFF18BAA1BE.

- Implemented, DEV-06/07. SourceSnapshot/CoreCSharpHlsRequestV2.cs:533,648 и CoreHlsSdkProjectCaptureAdapterV1.cs:279,598,665 согласуют NuGet, graphRoot, buildImports, DefineConstants и проверку подписанного manifest для каждого pinned узла с analyzers, включая нулевой выход. Независимая проверка подписи остаётся в Core. BridgeProvenanceCodecV2.cs:45,261 фиксирует входные байты и учитывает кратность ссылок.
- Implemented, R4-F16/22/26. В том же adapter строки 2731,2761,3065 отвечают за отдельный pin варианта, снятие точного root и обход DAG без декодирования невыбранных payload. Усилены проверки ledger v9/v10 и enrollment, WorkspaceAuthority/AuthorityStore.cs:90 запрещает restore поверх журнала. Лимит 32 архивных сегмента плюс активный, всего 2 162 688 run IDs. Новый ключ не очищает историю.
- PowerShell, Microsoft.CodeAnalysis.CSharp 5.9.0.0, ref pack net11.0 11.0.1, CSharpCompilation.Create(...).Emit(MemoryStream), exit 0. В памяти CSharpCapture 553984, CscLaunchProbe 31232, шесть файлов production codec 100864, WorkspaceAuthority 54784 байт. DLL не сохранялись. dotnet --version | Out-String — PowerShell exit 1, Win32 8 до старта dotnet. Полная сборка Companion и SDK build не подтверждены. Тесты не создавались и не запускались. Исторический HB-INT-06 exit 1 не локализован. R0-01 UnprotectedMasterRef остаётся внешним условием.
- Actual8080, SolutionFile.Parse и Microsoft.Build.Evaluation.Project.ReevaluateIfNecessary(), Get-FileHash, exit 0. C:\Users\Yuriy\Desktop\8080-emulator-net-master\emu8080.sln, emu8080.Core\emu8080.Core.csproj, Release net11.0 SDK 11.0.101, до targets 7 Compile, 0 ProjectReference. Ops.cs:87 ADC. SHA-256 решения 75B2DB955A000EB3C0EB0CA8CF5C57621A161AD16B186E100CAD1C5C7B558D91, проекта 88CA3E5AC5D4B53B55305E3D1A368E32B5A0F55A0AA42BE834419351470B31E6, Ops.cs B8EC21F18890DF180B9C9CBDDB54F6BFF48CBF0F47759156EF04463C1414B44A. Fresh Csc, qualified Linux executor с pinned runtime и доверенный signer недоступны. Snapshot/request/graph/receipt и no-source-write evidence не получены. CWHLS1017 открыт. CandidateOnly / NotAdmitted.
