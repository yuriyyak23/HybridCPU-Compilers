# Развитие HardwareBridge

Текущая интеграция и ограничения приведены в [STATUS](../current/STATUS.md).

Следующие задачи — постоянное content-addressed хранилище compiler inputs, bounded межпроцессные leases, нормализованный Compilation DAG и stage-level invalidation. Один workspace должен обслуживать несколько roots, сохраняя раздельные content identity и evidence запуска.

Действующие протоколы и capture-контракты находятся в тематических подпапках этого каталога.