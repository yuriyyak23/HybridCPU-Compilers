# HardwareBridge · текущее состояние

Рабочие изменения от HB `c4cf22f7`, Core `f0ba0434` и Studio `978518d5`. [Контракты capture, требования к развёртыванию v2 и границы проверки](HB-capture-workspace-c4cf22f.md). [Предыдущая сверка](HB-capture-workspace-8e89581c.md).

| Область | Действующий контракт |
|---|---|
| Capture | `CoreHlsCaptureEngineV1.Capabilities` объявляет capture v1–v11 и request v2–v17. Адаптер закрепляет compiler inputs, context, graph и snapshot, проверяет request и открывает root-specific запросы из удерживаемого snapshot. |
| Reuse | `ReuseProjectRequest` работает с живым run и точным scalar request pin. Для restart доступны `ProjectRequestReuseSchema` и `ReopenProjectRequest` с pins из доверенного каталога и новым lease. Studio использует reuse в живой сессии, подключение restart зависит от владельца authority и deployment pins. |
| Retention | `ReadProjectPin`, `ReplaceProjectPin`, `ReleaseProjectPin` поддерживают проверку версии ledger. `FindCompilerCheckpoints` и `WithRetainedCompilerCheckpoint` работают через retained catalog. Физический вариант требует `ReacquirePhysicalVariant` с retention ID и roots. Владелец освобождает lease через `Release`. |
| Scoped evidence | `hardwarebridge/execution-evidence/v2` связывает scope, подписанные launch records и фактические compiler output bytes. Core и Host должны сверить отдельные snapshot identities HB и Core. Host утверждает signer, проверяет isolation и атомарно погашает nonce через реализацию `ICoreHlsExecutionAuthorityV2`. |
| Actual8080 ADC | Проверка SDK imports и package inputs работает в пределах независимо закреплённых файлов. `sdkClosureComplete=false`. Для admission остаются доверенные SDK/import/package closure, compiler inputs, свежие Csc и generator observations и независимая attestation. |

Для `ExportSnapshotAddressed`, сборки generator pins, переходного запроса и создания binding receipt используйте объект запроса, который вернул store или engine. Ручная сборка DTO и подмена Run, Artifact или request pin отклоняются с CWHLS3001. Эта локальная привязка не сериализуется. Для передачи между процессами сохраняйте точные bytes и независимые pins, для восстановления через workspace используйте Reopen с новым lease. При reopen Csc receipt недоступен. Форматы envelope и receipt остаются v1.

В режиме привязки фактического запуска требуется явный `/nostdlib` или `/nostdlib+`. Генераторный профиль v3 с documentationMode=parse несовместим с `/doc:`. Для каждого узла с анализаторами нужны отдельные подписанные документы, включая нулевой результат. Windows Job для Csc ограничен 32 процессами и суммарной выделенной памятью 4 ГиБ в 64-битном хосте или 2 ГиБ в 32-битном. После неопределённой записи WorkspaceAuthority требует перезапуска для сверки журнала.

`ExportCaptureBindingReceipt()` для scalar и transition возвращает точные camelCase bytes v1 (до 32 КиБ) и SHA-256 этих байтов. Внутренний `receiptSha256` вычисляется по PascalCase ReceiptContent, включая явный null для отсутствующего scalarRequestSha256. Studio получает внешний pin через независимый канал утверждения.

Core `CSharpHlsExactCaptureBindingV1.Execution.cs`, метод `ReviewExecution`, уже читает `compilerOutput0` и при наличии `compilerOutput1` в порядке `compilerOutputPins`. Роли `out` и `refout` берутся из записи. Лишние строки отклоняются. Независимые доказательства изоляции и решение Core об applied policy остаются обязательными.

[Capture, restart и условия допуска](AD06-07-capture-retention-20261219.md) · [Контракт C# HLS](../architecture/csharp-hls.md) · [Совместимость и evidence](COMPATIBILITY.md)

Выборочные компиляции зафиксированы с исходными ревизиями и входами. Проверки live deployment, restart, Actual8080, E2E и qualification имеют статус NotRun.
