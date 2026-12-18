# HardwareBridge · дорожная карта Architecture 4.0

| Приоритет | Результат и критерий |
|---|---|
| P0 · DEV-06/07 | Замкнуть проверяемые SDK, ordered imports, package/build effects, Csc и generator inputs/outputs. Для Actual8080 ADC закрепить executable, argv, input/output bytes и подпись attestation. Совместно с Core проверить отказы CWHLS3011/3001/1017. |
| P0 · AD-07 / R4-F26 | Подтвердить существующие project pins, leases и BIR/Architecture/HWIR retention после restart, GC, отмены и смены graph/request pin. Совместно со Studio проверить ownership, точный reopen и release без локальной подмены. |
| P1 · DEV-15/20 | Развивать межстадийную инвалидацию и многокорневую работу на существующем workspace. Сохранять отдельные identities graph, semantic request, stage, run и publication. |
| P1 · QA | Проверить парные версии SDK/Core, bounded reopen и сквозной admission с действующими immutable pins. Учитывать отдельные доказательства для каждого режима. |

[Состояние](../current/STATUS.md) · [Capture](capture/HB_Exact_CSharp_HLS_Capture_V1.md) · [Совместимость](../current/COMPATIBILITY.md) · [Критерии интеграции](qualification/HB_INT_06_QA_Matrix.md)
