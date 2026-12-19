# HardwareBridge · текущее состояние

[Срез 19.12.2026 · capture, reuse, retention и границы проверки](AD06-07-capture-retention-20261219.md)

Срез 18.12.2026 по `d700cb3` и локальному изменению `SdkImportClosureV1`.

- `CoreHlsCaptureEngineV1` и `CoreHlsSdkProjectCaptureAdapterV1` закрепляют compiler inputs, проверяют request/graph/snapshot identity и открывают root-specific запросы из удерживаемого snapshot. Актуальную матрицу wire-версий ведёт [COMPATIBILITY](COMPATIBILITY.md).
- Workspace поддерживает project pins, продление lease, журнал публикации и точные retain/reacquire/release физического варианта. Studio использует BIR/Architecture/HWIR closure по BridgePin. Для работы необходимы закреплённая SDK и настроенная authority. Потеря pin закрывает authoritative reopen.
- Opt-in evaluation проверяет SDK imports, Compile и объявленные package assets по независимым pins. Результат имеет `sdkImportsVerified=true` и `sdkClosureComplete=false`. Полное trusted execution для Actual8080 ADC зависит от свежего Csc, generator observation и проверки подписи Core. [Граница CWHLS3011](CWHLS3011-sdk-import-closure-20261217.md)

Результаты проверок относятся к ревизиям и входам в [индексе evidence](evidence-index.json). Новый сквозной запуск и SDK build для этого документа — NotRun.

[План развития](../roadmap/README.md) · [Capture и workspace contract](../architecture/csharp-hls.md)
