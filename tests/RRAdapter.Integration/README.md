# Консольные интеграционные проверки Factoria

Используется .NET 10 и временное изолированное хранилище. Тесты выполняются
через доступный Factoria адаптер, не изменяя физические файлы Polar.DB.

```sh
# Быстрые проверки совместимости публичного интерфейса
dotnet run --project tests/RRAdapter.Integration/RRAdapter.Integration.csproj -c Release

# Существующая нагрузочная регрессия и аварийное открытие
dotnet run --project tests/RRAdapter.Integration/RRAdapter.Integration.csproj -c Release -- adapter-stress-all 12000

# Аварийное восстановление уровня Fog/IFDataService
dotnet run --project tests/RRAdapter.Integration/RRAdapter.Integration.csproj -c Release -- fog-recovery-all

# Журнал операций и восстановление при kill-процесса
dotnet run --project tests/RRAdapter.Integration/RRAdapter.Integration.csproj -c Release -- audit-crash-recovery
```

Группы тестов и ограничения подробно описаны в [общем README](../README.md)
и [документе протокола аудита](../../docs/DURABLE_OPERATION_JOURNAL.md).

Во всех проверках создаются одноразовые каталоги в системном `/tmp` или
временном каталоге платформы. Рабочие кассеты не открываются. Тестирование
бинарного формата, файловой целостности Polar.DB и переходов версий движка
здесь не проводится.
