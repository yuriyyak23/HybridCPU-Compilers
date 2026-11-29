# C# HLS capture: проверенный handoff

Для двухфайлового проекта `BridgeCaptureSmoke.csproj` (`src/Logic.cs`, `src/Helper.cs`, net11.0, Debug) Core SDK capture имел SHA-256 `907d65062ba8d27802c89f4c8359aaef89dfc35c03f3787debcfeb0da9008502`. Без generator observation Bridge отказывает с `CWHLS1017`.

Core `generator-request`, Linux observer и `attach-generated` дали capture v2 SHA-256 `977f83da8b2b5ca43df5ff9e5dd91724820a229fb0670489b7d00240b4d0163a`. Bridge создал request v9 SHA-256 `6aec0f01c840e5360e21466bdfb51f99aa2968e8aeb69a0616ff75e6befb774f`; Core Linux producer принял его и выпустил candidate HWIR и RTL. Эти результаты относятся к Core HEAD `e3a31cc` и HardwareBridge `1534f1c` с тогдашними локальными изменениями, а не к произвольной новой сборке.

Воспроизведение Bridge checks из каталога HardwareBridge:

```powershell
dotnet run --project Tests/CoreHlsRequestV2.ContractTests.csproj --no-restore
dotnet build Tests/HardwareBridge.V2.ContractTests.csproj --no-restore -v:q
```

Для имеющегося attached capture задать `HB_CORE_HLS_PROJECT_CAPTURE_IN` его абсолютным путём, `HB_CORE_HLS_PROJECT_CAPTURE_SHA256` его SHA и при необходимости `HB_CORE_HLS_PROJECT_REQUEST_OUT` путём нового request; затем выполнить первую команду. Для отрицательного прохода передать исходный capture и его SHA. Артефакты в системном TEMP являются локальными и могут отсутствовать; при отсутствии их нужно заново создать Core capture и observer workflow по документации Core.

Adapter сообщает `InvalidDataException` при некорректном capture или SHA и `OperationCanceledException` при отмене. `CWHLS1017` обозначает отсутствующее наблюдение генератора. Core CLI имеет собственные диагностические коды и проверяет подпись; эти поверхности ошибок не являются общей схемой.

Независимая RTL-проверка в этом проходе была `NotRun`, а evidence генератора — `StructuralOnly / NotEstablished`. Подробности текущих команд producer и схем принадлежат Core: `docs/csharp-hls-producer.md` и `schemas/csharp-hls-request.v9.schema.json` в его рабочей копии.
