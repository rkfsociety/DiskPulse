# DiskPulse

Кроссплатформенный анализатор и очиститель дисков для Windows и Linux (.NET 10 + Avalonia 12.1.6). Работает как самостоятельное desktop-приложение без постоянного запроса прав администратора/root при запуске и как подключаемый модуль (`diskpulse`) для экосистемы **PCPulse**.

## Архитектура

- `src/DiskPulse.Core` (`net10.0`) — бизнес-логика, модели, настройки, сервисы и платформенные реализации для Windows (`Win32`, реестр, Shell Recycle Bin) и Linux (`/proc/mounts`, FreeDesktop Trash, `dpkg`/`rpm`/`pacman`/`flatpak` + `.desktop`).
- `src/DiskPulse.Helper` (`net10.0`) — отдельный консольный/headless помощник (`DiskPulse.Helper.exe` / `DiskPulse.Helper`), вызываемый только по требованию через UAC (`runas`) или `pkexec`. Валидирует аргументы, пути обмена JSON, разрешённые корни и отклоняет traversal/symlink/reparse-point.
- `src/DiskPulse.PulseModule` (`net10.0`) — модуль PCPulse, реализующий `PCPulse.Contracts.IPulseModule`, корневой `DiskPulseRootView` и `module.json`. Все диалоги и подтверждения идут через `IPulseHostContext.Dialogs`.
- `src/DiskPulse.App` (`net10.0`) — standalone-оболочка на Avalonia (`ThemeVariant.Dark`), оборачивающая `DiskPulseModule` и `StandaloneHostContext`. Манифест Windows: `asInvoker` (без UAC при старте).
- `tests/DiskPulse.Tests` (`net10.0`) — модульные тесты сканирования, политики возраста, исключений, безопасности helper-протокола, Linux-парсеров и жизненного цикла `IPulseModule`.

## Возможности

- **Очистка и кэши**:
  - Windows: пользовательский `%TEMP%`, кэши браузеров (Chrome, Edge, Firefox, Brave, Vivaldi, Opera, Яндекс Браузер), приложений (VS Code, Discord, Slack), `CrashDumps`, `Minidump`, `D3DSCache`, `INetCache`, `thumbcache_*.db`, системные временные каталоги/WER/`SoftwareDistribution\Download`, корзина и кэши разработки (`NuGet`, `npm`, `Yarn`, `pnpm`, `pip`).
  - Linux: пользовательские `~/.cache`, кэши браузеров/приложений, `FreeDesktop.org Trash`, `/tmp` и `/var/tmp` (с защитой системных сокетов `systemd-private-*`, `.X11-unix`, `pulse-*`, `dbus-*`, `ssh-*`, `snap-private-tmp` и др.), `/var/crash`, кэши `apt`/`pacman`/`dnf`, кэши разработки.
- **Программы**:
  - Windows: чтение ключей `Uninstall` (64/32-бит), давность использования (`UserAssist` / `Prefetch`), штатный деинсталлятор, поиск и очистка остаточных файлов и записей реестра.
  - Linux: чтение `.desktop`-файлов и пакетов `dpkg` / `rpm` / `pacman` / `flatpak`, сопоставление с давностью использования (`recently-used.xbel`), открытие каталогов (`xdg-open`), поиск пользовательских остатков (`~/.config`, `~/.local/share`, `~/.cache`, `~/.var/app`), удаление через `pkexec` или подсказка пакетного менеджера.
- При сканировании временных файлов и кэшей обход пропускает папки из постоянного списка исключений. Исключённые файлы не учитываются в счётчике найденных файлов.
- Отмена сканирования проверяется и при обходе пустых каталогов. Перед очисткой корзины заново сверяются число объектов и объём; при изменении корзина пропускается до новой проверки. Это дополнительная защита, а не идентификация каждого объекта корзины (штатный интерфейс Windows возвращает только агрегированные значения).
- **Прочее**: диаграмма занятого места на выбранных томах, предварительный просмотр и фильтрация файлов с постоянным списком исключений, история очисток, экспорт отчётов в CSV/JSON.

## Сборка и тесты

Скрипт загружает `PCPulse.Contracts` 1.0.0 из релиза PCPulse `v0.1.2` в `.packages/contracts/` и проверяет SHA-256. DiskPulse по умолчанию использует локальный кэш NuGet `.nuget-cache/`, чтобы ранее загруженные сборки контракта с тем же номером версии не конфликтовали с lock-файлами.

```powershell
# Windows (PowerShell)
.\scripts\restore-contracts.ps1
dotnet restore DiskPulse.sln --locked-mode
dotnet test DiskPulse.sln -c Release --no-restore
```

```bash
# Linux (bash)
bash scripts/restore-contracts.sh
dotnet restore DiskPulse.sln --locked-mode
dotnet test DiskPulse.sln -c Release --no-restore
```

## Упаковка standalone-версий и модуля PCPulse

- **Windows standalone (`win-x64`)**:
  - `.\scripts\publish-windows.ps1` — собирает single-file `publish\win-x64\DiskPulse.exe` и `DiskPulse.Helper.exe`.
  - `.\scripts\build-installer.ps1` — собирает per-user установщик Inno Setup `publish\installer\DiskPulse-Setup.exe` (`PrivilegesRequired=lowest`, каталог `{localappdata}\Programs\DiskPulse`).
- **Linux standalone (`linux-x64` / `linux-arm64`)**:
  - `bash scripts/publish-linux.sh linux-x64` — собирает архив `publish/DiskPulse-<version>-linux-x64.tar.gz` со скриптом пользовательской установки `install.sh` (`~/.local/share/diskpulse`).
- **Модуль PCPulse**:
  - `.\scripts\package-module.ps1 -Runtime win-x64` (или `linux-x64` / `linux-arm64`) и `bash scripts/package-module.sh <rid>` создают в `publish/modules/`:
    - `diskpulse-module-<version>.manifest.json`
    - `diskpulse-module-<version>-<rid>.zip` (без дубликатов `PCPulse.Contracts.dll` и runtime `Avalonia.*`)
    - `diskpulse-module-<version>-<rid>.zip.sha256`

## Версия и данные пользователя

- Единый источник версии — `<Version>` в `Directory.Build.props`.
- В standalone-режиме данные хранятся в `%LOCALAPPDATA%\Cleaner` (Windows) или `~/.local/share/diskpulse` (Linux). В режиме модуля PCPulse используется переданный хостом `IPulseHostContext.ModuleDataDirectory`.

На Linux при заданном `XDG_DATA_HOME` данные standalone находятся в `$XDG_DATA_HOME/diskpulse`.

## Обновления и безопасная очистка

- Проверка обновлений доступна вручную в настройках standalone. Обновлением модуля управляет PCPulse.
- Windows обновляет текущую копию из `DiskPulse-win-x64.zip` после проверки SHA-256 и версий обоих файлов. Обновлятор сохраняет предыдущие файлы в `.diskpulse-update` и ждёт подтверждения инициализации окна. При ошибке выполняется откат, при следующем запуске незавершённая транзакция восстанавливается автоматически.
- Обновление сохраняет путь установки Inno и пользовательские данные. Метаданные Inno в списке установленных программ остаются от первоначальной установки. Для установки Portable-копии в профиль требуется оба исполняемых файла рядом друг с другом.
- На Linux настройки показывают способ обновления для пользовательской установки, системной установки, Flatpak, AppImage или переносимой копии. Для пользовательской установки проверьте SHA-256 архива нужной архитектуры, распакуйте его и запустите `install.sh`. Скрипт сохраняет копии обоих файлов на время замены. Системные пакеты обновляются своим менеджером.
- Поиск остатков ограничен точными совпадениями связанных названий и идентификаторами Flatpak. Общие каталоги и совпадения по подстроке не выбираются. Каталоги после очистки остаются на месте.
- Перед удалением проверяются границы пути, ссылки, размер и доступная отметка времени. Windows удерживает открытые дескрипторы каталогов и файла. Linux использует `openat`, `statx` и `unlinkat` с дескрипторами каталогов. При конкурентной подмене последней записи между проверкой и `unlinkat` остаётся окно гонки. Очистку каталогов, изменяемых недоверенными процессами, следует избегать.

### Обновление установленной копии Windows

Обновлятор определяет установку по регистрации Inno Setup и пути деинсталлятора.
Для установленной копии он загружает текущий и новый установщики из GitHub Releases,
проверяет SHA-256 и запускает новый установщик в прежнем каталоге. При ошибке
проверки регистрации или быстром завершении приложения помощник пытается
восстановить предыдущий выпуск его установщиком. Журнал находится в
`%LOCALAPPDATA%\<приложение>\Logs\installed-update.log`.

Автономная копия использует архивное обновление. Переход на установку в каталог
Portable требует подтверждения в установщике. Для явно согласованной тихой
установки предусмотрен параметр `/ALLOWPORTABLE=1`. Модулями PCPulse управляет
хост. Контрольные суммы подтверждают целостность относительно данных GitHub
Releases. Проверка цифровой подписи издателя не включена.

Для перехода со старого выпуска, обновлявшего установленную копию из ZIP, скачайте и запустите новый Inno Setup вручную в прежнем каталоге. Последующие обновления используют Inno Setup.
# Интерфейс PulseFam

Внутри PCPulse разделы DiskPulse доступны через компактную верхнюю навигацию.
Самостоятельное приложение сохраняет боковое меню. При узком окне карточки
перестраиваются в один столбец, содержимое главной страницы прокручивается.


## Обратная связь и обновления

Длительные действия показывают текущий этап и блокируют повторный запуск.
При скачивании отображаются объём и процент, если сервер сообщает размер.
Для установленной Windows-копии обновлятор проверяет SHA-256, код Inno Setup,
версию регистрации и файла, затем проверяет запуск нового процесса.
Подробности находятся в `Logs/installed-update.log` в каталоге данных приложения.
При ошибке сохраняется версия неудачного обновления. PCPulse не запускает
её автоматически повторно до смены версии, ручная попытка остаётся доступной.
Windows CI проверяет функции обновлятора под Windows PowerShell 5.1.
