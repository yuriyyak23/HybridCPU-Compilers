# C# HLS: граница HardwareBridge и Core

Состояние сверено с деревом HardwareBridge на HEAD `b2e81e2419e40ffc3d485689a012f245f806b69e`. Контракты Core и его рабочее дерево следует проверять перед новым выпуском.

`CoreCSharpHlsRequestV2.Write` сериализует явно переданные байты, выбранный root, intent, target, toolchain, source identity и canonical companion. `CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite` принимает Core SDK capture v1/v2 и внешний SHA-256 capture; он переносит compiler inputs в запрос, а смысловые поля получает от вызывающей стороны. Контракт `BridgeSourceSnapshotV1` и его digest отдельны от Core request.

Core SDK capture содержит роли sources, metadata references, defines, TFM, configuration, project SHA, graph и generator inputs. Bridge проверяет пути, SHA, размеры и cancellation; без observation или generated rows для generator inputs возвращается `CWHLS1017`. При signed attestation выбирается `circuitweave.csharp-hls-request/v9`; Core проверяет подпись с внешним pin открытого ключа. Bridge не удостоверяет исполнение генератора.

Core владеет semantic analysis, HLS lowering, HWIR, RTL и публикацией. Результат остаётся candidate; generator evidence `StructuralOnly / NotEstablished` не является независимой аттестацией исполнения. Intel8080 exporter ограничен ADD sum9 и не представляет полный процессор.

Реальный маршрут, SHA и команды: [handoff](../implementation/csharp-hls-handoff.md). Отдельный Csc raw capture импортируется Core как ограниченная byte inventory; он не заменяет SDK project capture и не доказывает исполнение компилятора.
