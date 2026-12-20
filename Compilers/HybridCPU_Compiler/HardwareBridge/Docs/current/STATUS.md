# HardwareBridge · текущее состояние

При утверждённом reopen `InputLease.CheckProjectInstances` проверяет физические пути и SHA-256 metadata references и входов генераторов. Для project используются пути относительно выбранного проекта, для SDK — относительно установки dotnet. Для NuGet требуется единственное совпадение идентичности пакета, пути asset и SHA в manifest. Для framework проверяются расположение reference pack, TFM, имя и SHA. Индекс путей ограничен сроком жизни lease. Отсутствие либо неоднозначность входа требует нового capture. Эта проверка не устанавливает происхождение пакета или факт запуска генератора.

При PublicationInterrupted доступны `PendingAdvance` и pins обоих выходов. После восстановления через ReadProjectPin и независимого рассмотрения текущей ревизии вызов `VerifyRecoveredPublication` сверяет workspace, slot, revision, capture, оба файла и workspace-owned stage roots под блокировкой. Он подтверждает текущее содержимое на момент чтения. Авторство предыдущей записи, дальнейшая неизменность выходов и живой lease требуют отдельных оснований. CLI не повторяет запись.

В рабочих копиях Core и Studio оба обработчика неопределённого Advance вызывают HB ReconcileProjectPin. При несовпадении поколения или ledger SHA результат остаётся конфликтом. Повторный Advance автоматически не выполняется. Проверка связки по исходникам, выполнение NotRun.

Для scoped evidence v2 обязателен AcquireApprovedInputLease. Обычный AcquireInputLease доступен для предварительной проверки плана. При получении утверждённого lease HB проверяет подписанный состав каталогов SDK до запуска evaluation. Последующие проверки сверяют точные имена с сохранённым набором и повторно обходят файловую систему. Независимая защита от добавления файлов и записи через mappings остаётся обязанностью Host.

Сверены HB `e7c6aec3`, Core `5ff20040`, Studio `4735bffa`. [Условия запуска, pin и recovery](HB-protected-capture.md). [Предыдущие контракты capture](HB-capture-workspace-c4cf22f.md).

Core теперь проверяет уникальность Compile внутри узла, порядок, использование inventory и сортировку compilerOutputPins. ExactEvaluationV1 отклоняет повторный Compile и расхождение написания пути с inventory. Общий файл в разных узлах допустим. Core по-прежнему отклоняет непустые packageIdentities и UpdateProvenance. SDK admission Actual8080 остаётся заблокированным.

Core CSharpHlsCompileService.Reopen.cs, ResumeApprovedAsync получает AcquireApprovedInputLease и проверяет срок действия через CheckLive. Studio CSharpHlsBridgeWorkspace.cs, ReopenCore передаёт revision. Реальное развёртывание и вызов не проверены. HB сверяет каждый обычный исходник с точным путём и SHA из lease. Для виртуальных generator inputs при наличии deployment approval требуется присутствие digest в manifest. Совпадение digest само по себе не доказывает исполнение генератора.

После неопределённого Advance используйте ReconcileProjectPin с исходным исключением. Проверяются workspace, slot, generation и SHA всего ledger. Проверьте retention возвращённого проекта отдельно. Более новая ревизия означает конфликт, даже если проект совпадает. После замены DLL нужно новое внешнее утверждение deployment.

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
