# Текущее состояние HardwareBridge

Сверка 2026-11-29: HardwareBridge HEAD `b2e81e2419e40ffc3d485689a012f245f806b69e`. C# HLS adapter поддерживает Core capture v1/v2 и request v2–v9; состав request зависит от входных данных. Проверенный путь и ограничения описаны в [архитектуре](../architecture/csharp-hls.md) и [handoff](../implementation/csharp-hls-handoff.md).

На проверенном capture Core принял request v9 и выпустил candidate HWIR/RTL. Независимая проверка RTL не выполнена, а подписанное observation не доказывает честность вывода недоверенного генератора. Для выпуска необходимо отдельно закреплять фактические версии и SHA сборок и входов.

`HardwareBridge.Companion.csproj` собирался на локальном дереве с 15 предупреждениями NU1608 об ограничениях версий Roslyn. Это локальный результат; он не подтверждает состояние hosted CI. Исторические CI gates, квалификация Processor и прочие отдельные программы приведены в [реестре](../roadmap/blockers.md) и [доказательствах](evidence-index.json) на указанных там ревизиях, а не являются результатами текущего C# HLS прохода.
