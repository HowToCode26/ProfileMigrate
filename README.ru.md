<div align="center">

# ProfileMigrate

**Портативная утилита для бэкапа, миграции профилей и установки ПО в Windows 10 / 11**

[![Latest Release](https://img.shields.io/github/v/release/HowToCode26/ProfileMigrate?style=flat-square&color=0078D4)](https://github.com/HowToCode26/ProfileMigrate/releases/latest)
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg?style=flat-square)](LICENSE)
[![.NET 10](https://img.shields.io/badge/.NET-10%20LTS%20(WPF)-512BD4?style=flat-square)](https://dotnet.microsoft.com/)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011%20(x64)-0078D4?style=flat-square)](#)

[English](README.md) | **Русский** • [Скачать последний релиз](https://github.com/HowToCode26/ProfileMigrate/releases/latest)

</div>

<p align="center">
  <img src="screenshot.png" alt="Интерфейс ProfileMigrate" width="900"/>
</p>

---

**ProfileMigrate** — автономная портативная утилита в одном `.exe` файле (**C# / WPF / .NET 10 LTS**) для системных администраторов. Позволяет надёжно переносить локальные и доменные (Active Directory) профили Windows 10/11, проверять целостность данных и быстро устанавливать софт прямо с флешки или сетевой папки.

## Основные возможности

| Вкладка | Что умеет |
| :--- | :--- |
| **1. Backup (Export)** | Адаптивный движок копирования на C# (длинные пути `\\?\`, Unicode, атомарная запись `.pmtmp`), подсчёт **SHA-256** на лету, **DriveGuard** (пауза и возобновление при случайном отвале флешки с подхватом новой буквы диска), проверка SMART дисков и HTML-паспорт ПК (`report.html`). |
| **2. Restore (Import)** | Предпросмотр **Dry-Run**, глобальный **Safe Mode** (не перезаписывает существующие файлы и ключи реестра) или режим обновления с архивацией оригиналов в `_PM_Replaced\`, переписывание путей в ярлыках `.lnk` через `IShellLinkW` и двухфазная расстановка **иконок рабочего стола** без конфликтов с доменными ярлыками. |
| **3. Software (Quick Install)** | Автоматическое сравнение программ **Старый ПК vs Новый ПК**. Приоритет установки: локальная папка `Installers\` (проверка подписи Authenticode и повтор при MSI `1618`) → `winget` (`--scope machine` + авторегистрация MSIX alias под elevated-админом) → прямая загрузка с официального сайта. |
| **4. USB & Archive** | Перенос бэкапов с флешки на сервер/HDD с обязательной проверкой SHA-256 и объёма перед удалением с флешки, плюс быстрая проверка целостности любого бэкапа (`checksums.sha256`). |

## Что переносится

- **Папки пользователя и OneDrive:** Рабочий стол, Документы, Загрузки, Изображения, Видео, Музыка, локальный OneDrive, Общий рабочий стол (файлы без `.lnk`) и дополнительные папки. Реальные пути берутся из `User Shell Folders` (работает с Folder Redirection и OneDrive KFM); облачные заглушки и временные lock-файлы MS Office (`~$*`) пропускаются автоматически.
- **8 браузеров:** Google Chrome, Microsoft Edge, Mozilla Firefox, Opera, Opera GX, Brave, Vivaldi и Yandex Browser — с безопасным слиянием `Local State` (сохраняет `os_crypt` нового ПК) и экспортом закладок в HTML.
- **Office и Outlook:** архивы `.pst`, подписи, `RoamCache`, шаблоны Word/Office, `.acl`, `.officeUI` (с мягким закрытием программ целевого пользователя перед копированием).
- **Рабочий стол, интерфейс и система:** живые координаты иконок рабочего стола (с переносом мешающих предустановленных ярлыков из `Public Desktop` в свободные ячейки), значки панели задач, обои, темы и настройки Проводника/мыши/спецвозможностей, Sticky Notes, Избранное, пользовательские шрифты, раскладки клавиатуры (включая `Substitutes`), сетевые диски, сетевые принтеры и принтер по умолчанию, Wi-Fi профили (опционально).
- **Безопасность и автообновление:** опциональное шифрование **AES-256-GCM** (`AppData_Bundle.zip.enc`), предупреждение об отсутствии BitLocker, безопасное монтирование/выгрузка `NTUSER.DAT` для оффлайн-профилей и встроенное автообновление через **GitHub Releases** с обязательной проверкой `.sha256`.

## Быстрый старт

1. Скачай **`ProfileMigrate.exe`** со страницы [Releases](https://github.com/HowToCode26/ProfileMigrate/releases/latest) и скопируй на флешку (**exFAT** или **NTFS**).
2. Запусти **`ProfileMigrate.exe`** от имени администратора (при запуске с USB включается ShadowRun — копия работает локально, чтобы не блокировать флешку).
3. На старом ПК создай бэкап во вкладке **1. Backup (Export)**.
4. На новом ПК (после первого входа целевого пользователя) выбери бэкап во вкладке **2. Restore (Import)**, при желании прогони **Dry-Run** и нажми **Start Restore**.
5. Перейди во вкладку **3. Software (Quick Install)** и доустанови недостающий софт одним кликом.

## Режим командной строки (CLI)

Поскольку `ProfileMigrate.exe` собран как GUI-приложение (`WinExe`), для получения кода возврата запускай его через `start /wait` (cmd) или `Start-Process -Wait -PassThru` (PowerShell):

```powershell
# Бэкап профиля
Start-Process -Wait -PassThru .\ProfileMigrate.exe -ArgumentList '/backup /profile:User1 /dest:E:\Backups /closeapps /passfile:C:\temp\pass.txt'

# Пробный прогон (Dry-Run) и восстановление
Start-Process -Wait -PassThru .\ProfileMigrate.exe -ArgumentList '/restore /src:E:\Backups\2026-12-10_PC_User1 /profile:User2 /dryrun /passfile:C:\temp\pass.txt'
Start-Process -Wait -PassThru .\ProfileMigrate.exe -ArgumentList '/restore /src:E:\Backups\2026-12-10_PC_User1 /profile:User2 /overwrite /closeapps /passfile:C:\temp\pass.txt'

# Проверка SHA-256 бэкапа
Start-Process -Wait -PassThru .\ProfileMigrate.exe -ArgumentList '/verify /src:E:\Backups\2026-12-10_PC_User1'
```

| Флаг | Описание |
| :--- | :--- |
| `/backup`, `/restore`, `/verify` | Режим работы |
| `/profile:<имя>` | Имя папки исходного или целевого профиля Windows |
| `/dest:<путь>` / `/src:<путь>` | Папка назначения (`/backup`) или папка с бэкапом (`/restore`, `/verify`) |
| `/dryrun` | Предпросмотр восстановления без изменения файлов и реестра |
| `/overwrite` | Режим обновления (`OverwriteOlder` + сохранение заменённых в `_PM_Replaced`) вместо Safe Mode |
| `/forcebrowsers` | Принудительно заменить файлы браузеров на целевом ПК |
| `/wifi` | Включить профили Wi-Fi в бэкап |
| `/closeapps` | Мягко закрыть браузеры и Office целевого пользователя перед переносом |
| `/passfile:<файл>` | Прочитать пароль шифрования AES-256-GCM из текстового файла |
| `/eco` / `/fast` | Принудительно задать режим производительности (`Eco` для HDD, `Fast` для SSD) |

**Коды возврата:** `0` — Успешно, `1` — Завершено с предупреждениями, `2` — Ошибка, `3` — Отменено, `4` — Неверные аргументы.

## Сборка из исходников

1. Установи **.NET 10 SDK**:
   ```powershell
   winget install -e --id Microsoft.DotNet.SDK.10
   ```
2. Запусти **`build.bat`** — скрипт прогонит все юнит-тесты **xUnit**, соберёт `Dist\ProfileMigrate.exe` и создаст `Dist\ProfileMigrate.exe.sha256`.

## Отказ от ответственности

Утилита изменяет файлы профиля пользователя и ветки реестра Windows на этапе восстановления. Перед очисткой исходного ПК всегда проверяй бэкап через **SHA-256** и при необходимости делай пробный прогон **Dry-Run**. Программа предоставляется «как есть», без каких-либо гарантий.

## Лицензия

Проект распространяется под лицензией **MIT** — подробности в файле [LICENSE](LICENSE).
