# Текущее состояние HardwareBridge

Сверка 2026-11-29: HardwareBridge HEAD `b2e81e2419e40ffc3d485689a012f245f806b69e`. C# HLS adapter поддерживает Core capture v1/v2 и request v2–v9; состав request зависит от входных данных. Проверенный путь и ограничения описаны в [архитектуре](../architecture/csharp-hls.md) и [handoff](../implementation/csharp-hls-handoff.md).

На проверенном capture Core принял request v9 и выпустил candidate HWIR/RTL. Независимая проверка RTL не выполнена, а подписанное observation не доказывает честность вывода недоверенного генератора. Для выпуска необходимо отдельно закреплять фактические версии и SHA сборок и входов.

`HardwareBridge.Companion.csproj` собирался на локальном дереве с 15 предупреждениями NU1608 об ограничениях версий Roslyn. Это локальный результат; он не подтверждает состояние hosted CI. Исторические CI gates, квалификация Processor и прочие отдельные программы приведены в [реестре](../roadmap/blockers.md) и [доказательствах](evidence-index.json) на указанных там ревизиях, а не являются результатами текущего C# HLS прохода.

## Смежный downstream-проход и проверяемость

Более поздние [статус Core](https://github.com/yuriyyak23/CircuitWeave/blob/master/docs/current/STATUS.md) и [статус Studio](https://github.com/yuriyyak23/CircuitWeave.Studio/blob/master/docs/current/STATUS.md) сообщают об ограниченном machine-local пути с request v10 до Core producer и обычного Studio loader, а также об отдельном ProjectReference graph. Это сообщения владельцев downstream на их собственных ревизиях и с их входами; они не подтверждают, что текущий HB master самостоятельно эмитирует v10 или что пройдены все защищённые paired gates. Проверяйте точные pins и конфигурацию в этих источниках перед воспроизведением.

Большие logs, proof и evidence могут храниться вне Git. Отсутствие файла в репозитории само по себе не означает, что прогон не выполнялся или что результаты недействительны. Вместе с тем без доступа к исходным материалам и проверенным pins нельзя независимо подтвердить их содержание. Фиксируйте такой результат как *reported; evidence unavailable for independent review*, а не как воспроизведённый. Документы не повышают candidate до verified RTL: для этого нужны отдельные критерии и независимые receipts.

При отсутствии требуемого generator observation действует fail-closed `CWHLS1017`; это не глобальное описание всех путей capture. Подробности и воспроизводимый объём ограниченного HB v9 см. в [handoff](../implementation/csharp-hls-handoff.md).

Историческая сверка от 2026-11-27, включая область поддержки v1/v2 и отказ v3/v4 на исследованной ревизии Core, сохранена в [отчёте о прогрессе](../roadmap/HardwareBridge_Progress_20261127.md). Её результаты и привязанные к SHA CI receipts нельзя переносить на более поздние ревизии без повторной проверки.
