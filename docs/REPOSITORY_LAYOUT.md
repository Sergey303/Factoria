# Структура репозитория Factoria

Принята схема, аналогичная Polar.DB:

| Каталог | Назначение |
| --- | --- |
| `src/` | Проекты библиотек, приложений и инструментов (в том числе исторические) |
| `tests/` | Контрактные, API и интеграционные тесты, временные тестовые данные |
| `docs/` | Архитектура, руководство, эксплуатация, документация приложений |
| `.github/workflows/` | Проверки CI |
| `Backup/` | Историческая папка; не является частью новой структуры исходников |

Существующие `.sln` оставлены с прежними именами, пути к проектам обновлены.
Сохранены названия сборок, пространства имён и имена `.csproj`.

## История перемещённых файлов

Первое изменение структуры было **отдельным коммитом только из перемещений** через
`git mv`, без переписывания содержимого. После этого обновлены `.sln`, `.csproj`,
CI, ссылки и оглавление. Git не хранит отдельный тип операции «переименование»:
он определяет его по сходству файлов между коммитами. Отдельный коммит позволяет
получить `R100` и при дальнейшем изменении содержимого.

Для проверки из корня репозитория:

```sh
git show --format= --name-status --find-renames=100% 7f91c93
# История прежнего документа теперь доступна по новому пути:
git log --follow -- docs/apps/CassConsoleApp.md
git log --follow -- docs/apps/SypBlazor.md
git log --follow -- docs/README.md
# История проекта при переезде в src/:
git log --follow -- src/Factograph.Data/Factograph.Data.csproj
```

Не переименовывайте и не переписывайте большие файлы в одном коммите: при
существенном изменении текста Git может перестать определять перенос как rename.

## Команды проверки

```sh
dotnet test Factoria.Tests.sln -c Release
dotnet build src/SypBlazor/SypBlazor.csproj -c Release
dotnet run --project tests/RRAdapter.Integration/RRAdapter.Integration.csproj -c Release
dotnet run --project tests/RRAdapter.Integration/RRAdapter.Integration.csproj -c Release -- adapter-stress-all 12000
dotnet run --project tests/RRAdapter.Integration/RRAdapter.Integration.csproj -c Release -- fog-recovery-all
```

Старые приложения могут требовать внешние кассеты, конфигурацию и платформенные
зависимости. Реструктуризация сама по себе не изменяет такие требования.
