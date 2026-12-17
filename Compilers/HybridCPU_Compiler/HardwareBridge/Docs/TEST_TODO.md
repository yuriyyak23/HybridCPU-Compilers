# HardwareBridge — очередь проверок

## R4-F26.a · CscLaunchProbe и постоянная привязка проекта

Проверки исполнения отложены. Использовать изолированный абсолютный каталог workspace и отдельный файл из 32 байтов ключа. Не публиковать ключ в журнале.

- Вход `--retain-hls-project` с закреплёнными входами `--bind-hls-request` без выходов и transition, с `--workspace`, `--authority-key-file`, `--project-id`, для пустого каталога с `--initialize true`. Проверить оба пути с observation и без него. Ожидать Retained с projectId, snapshotSha256, captureSha256 и compilerGraphSha256. Повтор использованного bound run должен быть отклонён.
- В новом процессе после освобождения lease и сборки незакреплённых объектов открыть `--reopen-hls-project` с тем же workspace, ключом и проектом, `--snapshot-sha256`, `--capture-sha256`, `--compiler-graph-sha256`, `--semantic-context`, `--request-output` и `--retention-manifest`. Проверить scalar и `--transition`, другой допустимый root, новый runId, SHA-256 фактических байтов и hasFreshCscEvidence=false. Не выдавать capture receipt или квалификацию generator observation.
- Конкурентная замена с `--previous-snapshot-sha256` и `--previous-capture-sha256` и двумя разными свежими capture. Только один победитель, его ответ соответствует его записи. Устаревший pin при reopen отклоняется до выдачи lease, даже если другой проект удерживает прежний blob.
- Неверные ключ и digest, испорченный blob, неполная пара предыдущих pins, отмена до commit и занятые выходные пути. Ожидать отказ без замены прежней публикации. При сбое между переименованиями возможен одиночный manifest, который нельзя принимать за готовый request. Отдельно проверить прежний bind с Csc receipt.
- Граница покрытия ограничена HardwareBridge. Нужны независимые проверки удержания BIR и физических вариантов, защиты от отката всего workspace и свежего подписанного Linux generator-observe.
