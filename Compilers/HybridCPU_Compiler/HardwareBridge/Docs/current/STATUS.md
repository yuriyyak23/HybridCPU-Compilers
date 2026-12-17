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