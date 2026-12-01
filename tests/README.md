# Factoria: тесты по назначению

Все проверки используют .NET 10 и временные изолированные данные. Реальные
кассеты и физический формат Polar.DB не затрагиваются.

## Контракты сервиса и данные Fog (xUnit)

Каталог `tests/Factograph.Data.Tests/`:

- `IFDataServiceContractTests.cs` — CRUD, права владельца, запись и сбои Fog,
  индекс по публичному контракту сервиса, конкурентная блокировка.
- `ServiceConsistencyContractTests.cs` — конкурентные чтения/обновления,
  источники с разными владельцами, кассеты и ссылки между Fog,
  детерминированная последовательность операций с повторными открытиями.
- `OperationAuditContractTests.cs` — полный аудит операций, последовательность,
  целостность кадров, отказ при недоступном журнале и клиентские повторы.

```sh
dotnet test tests/Factograph.Data.Tests/Factograph.Data.Tests.csproj -c Release
```

## Аварийное восстановление (реальные дочерние процессы)

Каталог `tests/RRAdapter.Integration/`:

- `FogRecoveryCrashTests.cs` — восстановление Fog, доступности записи через
  `IFDataService`, поисковых результатов и обратных ссылок после гибели процесса.
- `OperationAuditCrashTests.cs` — авария до/после подготовки, публикации,
  подтверждения операции, восстановление `commit`/`abort` без дубликатов и
  повтор клиентского запроса с `idempotencyKey`.

```sh
dotnet run --project tests/RRAdapter.Integration/RRAdapter.Integration.csproj -c Release -- fog-recovery-all
dotnet run --project tests/RRAdapter.Integration/RRAdapter.Integration.csproj -c Release -- audit-crash-recovery
```

Остановки моделируются через kill реального процесса, а не через
искусственное повреждение файлов Polar.DB. Ограничения работы при внезапном
отключении питания описаны в [протоколе аудита](../docs/DURABLE_OPERATION_JOURNAL.md).

## Нагрузка и повторное открытие

`AdapterStressRunner.cs` и `AdapterStressScenarios.cs` содержат ранее
реализованную нагрузочную регрессию (12 000 синтетических записей, обновления,
повторное открытие и остановка процесса после успешной записи). Эти тесты
**не расширялись** при внедрении журнала: никаких новых проверок Polar.DB.

```sh
dotnet run --project tests/RRAdapter.Integration/RRAdapter.Integration.csproj -c Release -- adapter-stress-all 12000
```

Существующие простые проверки адаптера запускаются без аргументов.

## HTTP и браузер

- `tests/FactographWebApi.Tests/` — HTTP-портрет, поиск и `503` при
  занятом/устаревшем экземпляре сервиса.
- `tests/SypBlazor.E2E/` — Chromium/Playwright: вход, просмотр, поиск,
  редактирование, сохранение, повторное открытие, конфликт и сохранность
  ссылок. [Инструкция E2E](SypBlazor.E2E/README.md).

```sh
dotnet test tests/FactographWebApi.Tests/FactographWebApi.Tests.csproj -c Release
bash tests/SypBlazor.E2E/run.sh
```

## Общее и CI

```sh
dotnet test Factoria.Tests.sln -c Release
dotnet run --project tests/RRAdapter.Integration/RRAdapter.Integration.csproj -c Release
```

`.github/workflows/rradapter-integration.yml` запускает быстрые проверки
сборки, сервиса, HTTP и адаптера. `.github/workflows/factoria-extended.yml`
запускает отдельные группы нагрузки, восстановления Fog и восстановления
журнала ежедневно и по ручному запросу.

**Граница ответственности:** работа с Polar.DB ограничена штатным публичным
API адаптера. Тесты этой библиотеки и её внутреннего формата принадлежат
репозиторию Polar.DB.
