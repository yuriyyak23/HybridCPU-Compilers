# HardwareBridge · текущее состояние

Статическая сверка HB `0eb2dc2d`, Core `aea65eaf` и Studio `dee90ccb`.

| Область | Действующий контракт |
|---|---|
| Capture | `CoreHlsCaptureEngineV1.Capabilities` объявляет capture v1–v11 и request v2–v17. Адаптер закрепляет compiler inputs, context, graph и snapshot, проверяет request и открывает root-specific запросы из удерживаемого snapshot. |
| Reuse | `ReuseProjectRequest` работает с живым run и точным scalar request pin. Для restart доступны `ProjectRequestReuseSchema` и `ReopenProjectRequest` с pins из доверенного каталога и новым lease. Studio использует reuse в живой сессии, подключение restart зависит от владельца authority и deployment pins. |
| Retention | `FindCompilerCheckpoints` и `WithRetainedCompilerCheckpoint` работают через retained catalog. Физический вариант требует `ReacquirePhysicalVariant` с retention ID и roots. Владелец освобождает lease через `Release`. |
| Scoped evidence | `hardwarebridge/execution-evidence/v2` связывает scope, подписанные launch records и фактические compiler output bytes. Core и Host должны сверить отдельные snapshot identities HB и Core. Host утверждает signer, проверяет isolation и атомарно погашает nonce через реализацию `ICoreHlsExecutionAuthorityV2`. |
| Actual8080 ADC | Проверка SDK imports и package inputs работает в пределах независимо закреплённых файлов. `sdkClosureComplete=false`. Для admission остаются доверенные SDK/import/package closure, compiler inputs, свежие Csc и generator observations и независимая attestation. |

Текущий HB scoped v2 с `compilerOutput0` / `compilerOutput1` требует согласования reader Core. В Core `ReviewExecution` отвергает лишние raw records. До согласования формата маршрут остаётся заблокирован, выводы об isolation и applied policy требуют независимого evidence.

[Capture, restart и условия допуска](AD06-07-capture-retention-20261219.md) · [Контракт C# HLS](../architecture/csharp-hls.md) · [Совместимость и evidence](COMPATIBILITY.md)

Выборочные компиляции зафиксированы с исходными ревизиями и входами. Проверки live deployment, restart, Actual8080, E2E и qualification имеют статус NotRun.
