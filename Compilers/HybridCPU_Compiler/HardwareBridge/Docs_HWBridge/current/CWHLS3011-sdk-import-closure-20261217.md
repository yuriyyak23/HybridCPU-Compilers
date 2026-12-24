# CWHLS3011 · SDK/import producer progress

Изменены HWIR/EvaluatedProjectGraph/Program.cs и новый SdkImportClosureV1.cs. Исходники Core и Actual8080 не менялись. Это частичная реализация проверяемой closure. Полная compiler admission Actual8080 остаётся Blocked.

## Реализованная цепочка

Существующая graph evaluation команда принимает опциональные --input-pin-manifest=<absolute path> и --input-pin-manifest-sha256=<independent lowercase SHA-256>. Вместе они подключают SdkImportClosureV1.Open до создания ProjectGraph. Используется существующий manifest hybridcpu.hardwarebridge.csharp-hls-exact-evaluation-contract/v1, contractVersion 1.0.0-rc.1 с прежним pending-owner-review. Это не утверждение о новом approved contract.

Open сверяет manifest bytes, rootProject, sdkDirectory и точный набор incoming globalProperties. Читает независимо предоставленные pins, сверяет path/length/SHA-256, удерживает Windows FileShare.Read handles до завершения публикации. Все файлы выбранного sdkDirectory должны присутствовать в pins. Также проверяются загруженный Microsoft.Build.dll, project и normative contract. Pins автоматически не генерируются и не переодобряются. Ограничения составляют 20000 файлов, 128 MiB на файл, 4 GiB суммарно и 2 MiB manifest. Reparse inputs и ancestors отклоняются. Иные платформы отклоняются из-за отсутствия реализованного доказательства неизменности через sharing leases.

Verify повторно оценивает узлы с их actual globals через RecordDuplicateButNotCircularImports и сравнивает TFM/configuration/Compile с ProjectGraph. Фиксирует ImportsIncludingDuplicates в порядке с owner/condition/SDK и требует каждый импорт в pin set. Проверяет Compile и ProjectAssetsFile. Для package libraries из assets требует единственный существующий package directory и все объявленные файлы, включая транзитивные зависимости, analyzers и imports. Относительные пути без traversal. Перед публикацией SDK перечисляется снова, все pins перепроверяются по retained handle и текущему path binding.

В hardwarebridge.evaluated-project-graph/v2 опциональный sdkImportClosure содержит ordered imports, assets identities, полный перечень pins и конкретные remainingEvidence. Поле отсутствует при прежнем вызове без opt-in. Результат остаётся evaluation-only-unqualified, sdkImportsVerified=true относится к перечисленным проверкам, sdkClosureComplete=false отражает непокрытые зависимости. Existing capture-exact-evaluation-v1 не повышает полноту.

Маршрут требует заранее подготовленного изолированного launcher для evaluation. Он не исполняет targets и restore. Он также не является sandbox для property functions MSBuild и SDK resolvers. Pins файлов проверяют содержимое, но не доказывают отсутствие незарегистрированных probes и побочных эффектов evaluation.

## Почему полная цель не завершена

Core src/CircuitWeave.Cli/CSharpHlsExactCaptureBindingV1.cs L277 требует sdkClosureComplete=true. L287–288 затем безусловно отказывает при любом PackageIdentities или UpdateProvenance. Actual8080 emu8080.Core.csproj содержит Microsoft.Extensions.Logging.Abstractions 11.0.0. Удаление package identities для обхода consumer несовместимо с полнотой.

Кроме package verifier остаются отсутствие authoritative negative filesystem probe inventory, точная identity runtime/resolver/environment и связь с actual target-time Csc closure. Проверка всех SDK файлов и imported files не доказывает эти категории. Требуется согласованное расширение Core verifier для package/Update evidence и capture evidence, а также approved frozen evaluation environment. В read-only Core это не исправляется. Новый producer output не передаётся автоматически в exact binding и не выдаётся за accepted evidence.

Для полного решения владелец Core должен определить и реализовать проверку resolved package identities и допустимого SDK/import evidence, сохранив unknown mandatory semantics отказ. Владелец execution предоставляет утверждённую immutable SDK/runtime/package/project closure и наблюдения probes и actual Csc. Необходимо обеспечить no-source-write ещё до restore/evaluation.

## Проверка

Roslyn 5.9.0.0, reference pack Microsoft.NETCore.App.Ref 11.0.1. В памяти скомпилированы все пять production .cs EvaluatedProjectGraph. Ссылки взяты из SDK 11.0.101, Microsoft.CodeAnalysis.Common 5.12.0 и существующих CscWindowsTaskEventProjector/CscObservationV2Assembler/CscExecutionCrosswalkProducer DLL. Финальный Emit(MemoryStream) успешен, 211968 байт, ошибок и предупреждений нет. Это проверка компиляции с существующими зависимостями. Полная MSBuild сборка не выполнялась.

Тесты, qualification, Actual8080 evaluation/capture, restore, выполнение нового маршрута и независимая проверка runtime — NotRun. Approved inputs и baseline не пересоздавались. Полная SDK/import closure не заявляется реализованной или подтверждённой.
## Продолжение producer closure

SdkImportClosureV1 теперь сверяет membership каждого SDK directory до и после evaluation, требует pins для process image и всех загруженных managed assemblies, фиксирует framework/architecture и SHA-256 полного environment без вывода значений. Изменение environment вызывает отказ. Для каждого проекта учитываются положительные и отрицательные ancestor probes global.json, Directory.Build.props/targets, Directory.Packages.props и NuGet.Config. Положительные результаты требуют approved pins. Изменение результатов между наблюдениями вызывает отказ.

Это реализованные проверки стабильности. Они не являются полной трассой отрицательных обращений MSBuild. Directory snapshots не обнаруживают временное создание и удаление между наблюдениями. Environment digest не является независимо утверждённым environment pin. Полнота загрузок native libraries и custom SDK resolvers не установлена. sdkClosureComplete=false сохранён.

Для target-time связи остаётся существующий CSharpCapture/CoreHlsCaptureEngineV1.CaptureAndBindWithObservation, требующий точные host log, RSP, target receipt и independent file observation pins. Переоценка ProjectGraph не переносит эту evidence. Текущий graph sidecar не содержит подтверждённого общего execution identity с указанным маршрутом. Внедрение такой связи без согласованного Core reader и реальных observation receipts означало бы неподтверждённое повышение статуса.

Компиляция EvaluatedProjectGraph выполнялась через Roslyn Emit в памяти. Выполнение evaluation, Actual8080 capture, тестов и qualification не производилось. Для полного покрытия probes нужен launcher/observer, регистрирующий actual failed opens и directory enumeration с process/run identity, и frozen namespace либо независимое доказательство неизменности на всём интервале. Такие evidence в текущей задаче не получены.