# Отдельный UI smoke DiskPulse — только синтетические данные

Это отдельный исполняемый fixture, отсутствующий в DiskPulse.sln и не включённый в обычные сборки, пакеты standalone или PCPulse. Не добавляет пакеты и не меняет lock-файлы. Использует настоящий Avalonia desktop runtime и реальные скомпилированные `VolumeFileIndexPanel`, историю папок, дерево, Treemap и таблицу через явное внедрение синтетических делегатов. Ни один делегат не обращается к файловой системе, живому тому, журналу, сети, драйверу или helper. Неизвестный вызов завершается ошибкой, а не переходит к штатному сервису. Имена, GUID и пути исключительно фикстурные. Не запускать основное приложение в качестве замены этого fixture.

## Запуск на одноразовом runner

Нужны .NET 10 SDK и рабочий desktop display. Windows runner должен позволять открывать окна не менее 1920×1080; Linux требует X11, Xvfb с виртуальным экраном не менее 2048×1152 и обычные графические библиотеки Avalonia/Skia. В текущем managed Dot Cloud нет dotnet/Xvfb/DISPLAY и write sandbox; здесь fixture не выполнен. Отсутствие GUI — блокер, не успех/не визуальный тест. Не требуются права администратора приложению.

Windows PowerShell:

```powershell
.\scripts\restore-contracts.ps1
dotnet restore DiskPulse.sln --locked-mode
dotnet restore tests/DiskPulse.UiSmoke/DiskPulse.UiSmoke.csproj --no-dependencies
dotnet build tests/DiskPulse.UiSmoke/DiskPulse.UiSmoke.csproj -c Release --no-restore
dotnet run --project tests/DiskPulse.UiSmoke/DiskPulse.UiSmoke.csproj -c Release --no-build --no-restore
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
git diff --exit-code -- '**/packages.lock.json'
```

Linux shell:

```bash
bash scripts/restore-contracts.sh
dotnet restore DiskPulse.sln --locked-mode
dotnet restore tests/DiskPulse.UiSmoke/DiskPulse.UiSmoke.csproj --no-dependencies
dotnet build tests/DiskPulse.UiSmoke/DiskPulse.UiSmoke.csproj -c Release --no-restore
command -v xvfb-run >/dev/null || { echo "GUI fixture unavailable: xvfb-run not installed"; exit 2; }
xvfb-run -a -s '-screen 0 2048x1152x24' dotnet run --project tests/DiskPulse.UiSmoke/DiskPulse.UiSmoke.csproj -c Release --no-build --no-restore
git diff --exit-code -- '**/packages.lock.json'
```

Если hosted Windows ограничен меньшим экраном, дополнительно можно запускать режим `-- --hosted-small` (1000×700 в обоих synthetic frames, RU/EN). Это отдельный меньший тест, не подтверждение запрошенных 1280×720 и 1920×1080; полный режим остаётся по умолчанию и должен сообщить блокер при недостаточном размере.

Fixture требует фактический `Window.Show()`, циклическую работу dispatcher, проверяет размер client area после layout (если размер меньше заявленного, тест падает), поступление фокуса, routed button events и реальный переход между содержимым вкладок. Выполняются четыре сценария: 1280×720 standalone-style, 1920×1080 embedded-style, каждый в ru-RU/en-US.

- Фактическая локализованная кнопка поиска; первая/вторая страницы и точные offsets 0/100, 30 строк второй страницы.
- Продолжение уже начатого запроса после ухода на другую страницу; при возврате остаётся результат без повторного вызова.
- Не подтверждённое создание снимка отменяется при уходе, делегат записи не вызывается. Следующий явный запрос с согласием вызывает делегат ровно один раз.
- Фактическое открытие папки из таблицы, запись числового наблюдения после согласия, размещение настоящего контрола графика, переход на ранее сохранённую папку, явная отмена активной операции и освобождение admission.
- Синтетический host не позволяет производственным операциям обратиться к реальному диску. Вывод PASS только после всех проверок; ошибка или отсутствие платформы возвращают ненулевой exit code. Скриншот не имитируется.

## Границы доказательства

Это **живой synthetic UI test**, когда его реально запустили на display, но не полноценный тест штатного `MainWindow` или установленного PCPulse. Фикстурные standalone/embedded frames используют аналогичный механизм ContentControl, не являются самим хостом. Клики проходят через настоящие Avalonia routed events, а не через ОС-мышь; проверки фокуса/layout реальны, но не заменяют ручную визуальную оценку контраста/шрифтов/масштаба. В обычном `--startup-smoke-test` Windows проверяется создание кэшированного view через `SetupWithoutStarting`, Linux без DISPLAY пропускает даже создание view. Ни это, ни структурные/геометрические unit tests не подтверждают runtime GUI.

Для полноценной приёмки установленного standalone и PCPulse необходимо отдельное согласованное окружение с фикстурной инвентаризацией вместо живого `InitializeHeaderAndState` (конструктор корневого view автоматически читает сведения о накопителях и запускает диаграмму использования). В этой поставке production startup не меняется. Не проверены реальные драйверы, hardware, диалоги провайдера выбора файлов, USN/SMART на настоящих устройствах, внешний вид программ/настроек/очистки, живой модуль PCPulse и end-to-end взаимодействие с ОС. Не выдавать fixture или непроверенную инструкцию за успешный GUI прогон.

## Проверенный результат hosted CI

Кандидат `4734cc513289942a1e8dbf63f23f0db293fd5230`, отдельный запуск [52294211247](https://github.com/rkfsociety/DiskPulse/actions/runs/52294211247): Linux Xvfb job 161724920809 — все четыре окна фактически 1280×720 и 1920×1080 RU/EN, PASS; Windows job 161724921517 — все четыре окна режима hosted-small фактически 1000×700 RU/EN, PASS. Отдельная проверка требуемого полного размера Windows не пройдена: максимально полученный client 1028×720 вместо 1280×720, тест завершился с явным сообщением о недоступном размере. Это не ошибка верстки, но и не подтверждение запрошенного размера Windows. Нет доказательства реального установленного хоста PCPulse или рабочей машины пользователя.
