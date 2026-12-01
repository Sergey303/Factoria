# Factoria: переход на .NET 10

Все 19 проектов в `src/` переведены на .NET 10:

- 18 проектов с современными `.csproj`: `net10.0`;
- `src/CManager/CManager.csproj`: `net10.0-windows`, SDK-style,
  `UseWPF=true`, `EnableWindowsTargeting=true`.

Все три тестовых проекта используют `net10.0`. CI использует .NET SDK 10.
`Microsoft.AspNetCore.Mvc.Testing` тестового HTTP-проекта согласован с
`net10.0` (версия пакета 10.0.0).

Библиотека `Polar.DB` остаётся на версии **3.1.1**; обновление целевой
платформы приложения не требует обновления пакета Polar.DB.

## CManager и обратная совместимость

`CManager` ранее был WPF-проектом .NET Framework 4.6.1 со старым форматом
`.csproj`. Проект переведён на SDK-style Windows Desktop .NET 10, при этом
сохранены исходники, XAML, ресурсы, `Properties/AssemblyInfo.cs`,
`Properties/Settings.Designer.cs` и ссылки на три существующие сторонние DLL
в `src/CManager/dlls/`.

Компиляция `net10.0-windows` на Linux при установленном Windows targeting pack
подтверждает только сборку, **не работу WPF на Windows**. Старые DLL могут
использовать .NET Framework API и требуют отдельного Windows smoke-теста
на настоящих кассетах. `CManager` не является кросс-платформенным приложением.

Поскольку WPF 4.6.1 не совместим по бинарному контракту с .NET 10 во всех
случаях, релиз/развёртывание не утверждается без Windows-проверки.

## Команды

```sh
dotnet --version
dotnet test Factoria.Tests.sln -c Release
dotnet build Factoria.sln -c Release
dotnet build src/CManager/CManager.csproj -c Release
dotnet run --project tests/RRAdapter.Integration/RRAdapter.Integration.csproj -c Release -- adapter-stress-all 12000
dotnet run --project tests/RRAdapter.Integration/RRAdapter.Integration.csproj -c Release -- fog-recovery-all
```

Для .NET 10 требуется соответствующий runtime в окружении запуска. Прежние
`net8.0`, `net9.0`, `net7.0` сборки/запуски больше не являются целью этих
проектов. Обновление CI проверяет тестовые контракты и Blazor, но не заменяет
ручную проверку пользовательских сценариев старых приложений.
