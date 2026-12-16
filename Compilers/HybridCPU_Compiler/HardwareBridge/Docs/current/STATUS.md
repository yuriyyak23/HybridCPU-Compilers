# Состояние HardwareBridge

Production capture проходит через CSharpCapture/CoreHlsCaptureEngineV1 и SourceSnapshot/CoreHlsSdkProjectCaptureAdapterV1.

- AdaptAndPin закрепляет неизменяемые compiler inputs, копирует и хеширует запрос порциями с проверкой отмены.
- CoreHlsSnapshotStoreV1 повторно использует JsonElement графа по SnapshotSha256 между активными leases. Root, intent, target, Companion и evidence остаются собственными для каждого run.
- Квота резервируется до commit. Release отзывает lease, активные читатели удерживают память до завершения. Учёт памяти консервативен на каждый run.
- CoreHlsCompilationSnapshotV1.CreateRequest формирует новые запросы для roots из закреплённого snapshot.

Capture production и четыре contract test файла прошли выборочную компиляцию Roslyn в памяти. Это не подтверждает полный SDK build или выполнение contract hosts.

Квалифицированный Linux generator-observe для Actual8080 ADC требует закреплённых runtime, входов и подписанного manifest/attestation. Найденные DiagnosticOnly/NotAdmitted observations эту границу не закрывают.

Открыты постоянное content-addressed хранилище, межпроцессные leases, нормализованный DAG и инвалидация стадий по версии контракта, target, toolchain и policy. Аппаратная семантика и admission принадлежат Core.