# Установка ExecutionV2 для H3 v4

Запуск из повышенного cmd.exe на Windows x64 с PowerShell 7.6 в Program Files. Используйте доверенную копию всех трёх файлов из этого каталога. Параметры передаются по имени. Обозначения в процентах ниже относятся к заранее переданным администратору публичным данным. Секретные ключи установщик не принимает.

```bat
provision-execution-v2.cmd -PrincipalsPath "%PRINCIPALS_JSON%" -GovernancePath "%DEPLOYMENT_JSON%" -SignersPath "%SIGNERS_JSON%" -GovernanceKeySha256 "%GOVERNANCE_SHA256%" -AttemptId "%ATTEMPT_ID%" -CompilerWitnessKeySha256 "%WITNESS_SHA256%" -AdoptEmptyCircuitWeaveAncestors -WhatIf
```

С флагом `-WhatIf` запись отключена. Для установки с утверждёнными входами администратор убирает этот флаг. `-AdoptEmptyCircuitWeaveAncestors` разрешает заменить ACL только выделенной цепочки HKLM64 SOFTWARE\CircuitWeave → HardwareBridge → ExecutionV2, принадлежащей Administrators, без значений и соседних подразделов. Если CircuitWeave ещё не существует, флаг не нужен. Установщик предназначен для начальной установки. Для существующей политики и ротации попыток он отказывает. При ошибке после начала записи возможна частичная конфигурация. Не удаляйте журнал использованных nonce. Требуется сверка администратором перед продолжением.

## Входы и владельцы

* G1 deployment предоставляет утверждённый UTF-8 JSON без BOM, до 65536 байт на файл. Используйте точные camelCase поля из ScopedExecutionStore.Principals (hardwarebridge/execution-principals/v2, включая workerSid), ScopedExecutionStore.Governance (hardwarebridge/machine-deployment/v1) и ScopedExecutionSigners.Signers (hardwarebridge/execution-signers/v1). Указанные имена файлов в исходниках содержат части класса ScopedExecutionHost. Принимаются восемь разных SID пользователей и служб. Администратор проверяет их членство в группах и раздельность ролей.
* Независимый владелец governance передаёт SHA-256 DER SPKI P-256 отдельно от JSON. Проверяются точные байты statement, SHA-256, подпись P1363, защищённый ref и оба commit. G2 передаёт отдельный SHA-256 ключа compiler witness. Оба значения — 64 строчные hex-цифры. Идентификатор попытки выдаёт issuer. Не выводите доверенный pin из устанавливаемого документа.
* Перед запуском host требуются утверждённые файлы deployment, ключи подписантов, выделенные локальные NTFS-каталоги inbox, nonceRoot, controlRoot, witnessRoot и их ACL. Установщик не создаёт эту инфраструктуру. ReadPolicy, ReadSigners, VerifyGovernance и VerifyProtectedDeployment повторно проверяют условия запуска и связь с challenge.

В ExecutionV2 записываются REG_BINARY Signers, GovernanceKeySha256, Deployment.<guid D>, CompilerWitnessKeySha256.<guid D> и последним Principals. Attempts разрешает создание дочерних ключей issuer, Spent — broker. SetValue наследуется их дочерними ключами. Запись конкретной попытки и резервирование nonce выполняют штатные CreateOnce и broker. Скрипт не выдаёт admission и не запускает Actual8080.
