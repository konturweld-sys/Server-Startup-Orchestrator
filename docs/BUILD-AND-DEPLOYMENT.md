# Сборка и развёртывание Server Startup Orchestrator

## 1. Требования к среде сборки и политика SDK

- Базовая версия SDK закреплена в корневом global.json: version 10.0.100.
- Политика rollForward: latestFeature.
- Локальная сборка подтверждена на .NET SDK 10.0.100.
- GitHub Actions использует SDK 10.0.x на ubuntu-latest и windows-latest.
- SDK и Visual Studio устанавливаются только на рабочую станцию. Self-contained пакет не требует .NET Runtime на целевом сервере.

## 2. Проверка и автономная публикация (win-x64)

Windows job выполняет Core assertions, собирает Worker, запускает smoke test, публикует self-contained пакет и проверяет уже опубликованный EXE. Готовый пакет загружается как GitHub Actions artifact **ServerStartupOrchestrator-win-x64** (срок хранения — 14 дней).

Для локальной сборки на рабочей станции:

~~~powershell
dotnet run --project tests/ServerStartupOrchestrator.Core.Tests/ServerStartupOrchestrator.Core.Tests.csproj -c Release

dotnet publish src/ServerStartupOrchestrator.Worker/ServerStartupOrchestrator.Worker.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o .\publish\win-x64

.\publish\win-x64\ServerStartupOrchestrator.Worker.exe --smoke-test
~~~

Публикация содержит Worker EXE, TELEGRAM-COMMANDS.txt и tools/Configure-Telegram.ps1. Не включайте серверный INI, DPAPI ciphertext или другие производственные секреты в артефакт.

Проверка конфигурации выполняется отдельно с копией целевого шаблона и временными тестовыми значениями. Не используйте реальный Telegram token, AdminChatId или производственные секреты в локальных тестах.

## 3. Эталонный шаблон целевой конфигурации

Файл config/ServerStartupOrchestrator.win-vaj2lg8gnkm.template.ini содержит 15 целевых компонентов. Он предназначен для подготовки Фазы 6.2, а не для непосредственного запуска с незаменёнными плейсхолдерами.

- DryRun=true
- ActionsEnabled=false
- ActionPolicy=ObserveOnly для всех 15 компонентов
- SQLAgent$SQLEXPRESS исключена: служба оставлена отключённой
- rphost.exe остаётся только наблюдаемым managed process

Gitea использует локальный health endpoint http://127.0.0.1:3000/api/healthz с ожидаемым HTTP 200. SOLIDWORKS Electrical зависит от SQL Express через RequiredDependencies=sql-express.

## 4. Подготовка каталогов и NTFS ACL на целевом сервере

Рабочие каталоги размещаются в C:/ProgramData/ServerStartupOrchestrator:

- State — транзакционное хранилище RecoveryStateSnapshot и maintenance-state.json.
- Notifications — постоянный файловый Outbox Telegram.
- Logs — резерв под файловые логи; в целевом шаблоне FileLogEnabled=false, используется Windows Event Log.

Доступ ограничивается отключением наследования и выдачей FullControl только для NT AUTHORITY/SYSTEM и BUILTIN/Administrators. ACL проверяются до запуска службы; ACL существующих каталогов приложений не изменяются.

## 5. Первоначальное подключение Telegram (один раз на сервере)

Worker расшифровывает EncryptedBotToken с DataProtectionScope.CurrentUser. Служба работает под NT AUTHORITY\SYSTEM (LocalSystem), поэтому шифрование выполняется на целевом сервере в интерактивном процессе именно под LocalSystem.

В пакет входит tools/Configure-Telegram.ps1. Скрипт:

- проверяет SID текущего процесса и отказывается работать не под LocalSystem;
- запрашивает числовой AdminChatId и один или несколько AllowedUserIds;
- запрашивает токен через скрытый SecureString-ввод, не принимает токен в аргументах командной строки;
- шифрует токен DPAPI CurrentUser и записывает Base64 ciphertext в EncryptedBotToken;
- включает Telegram и интерактивные команды, не меняя остальные параметры INI;
- сохраняет резервную копию INI и заменяет файл атомарно;
- не останавливает и не запускает службы; если служба оркестратора запущена, скрипт отказывается изменять INI.

Порядок первоначальной настройки после отдельного разрешения на работу с Production:

1. Скопировать пакет в C:/Program Files/ServerStartupOrchestrator, сохранив подпапку tools.
2. Убедиться, что служба ServerStartupOrchestrator остановлена (скрипт сам не останавливает службу).
3. На сервере определить номер текущей интерактивной RDP-сессии командой query session.
4. Запустить PsExec64.exe из Microsoft Sysinternals из повышенной консоли, подставив номер текущей сессии:

~~~powershell
$SessionId = 2 # замените на номер вашей текущей RDP-сессии из query session
.\PsExec64.exe -accepteula -i $SessionId -s powershell.exe -NoProfile -ExecutionPolicy Bypass -File "C:\Program Files\ServerStartupOrchestrator\tools\Configure-Telegram.ps1"
~~~

5. В открывшемся окне ввести AdminChatId, AllowedUserIds и токен. Токен вводится скрыто; не передавать его через аргументы, файлы, чат или Git.
6. Проверить, что скрипт сообщил об успешной записи и создал резервную копию INI.
7. После этого при обновлениях программы INI и maintenance-state.json сохраняются; токен и ID повторно не вводятся.

Если токен уже настроен, скрипт откажется перезаписывать его без явного параметра -Force. При ротации токена запускать -Force только осознанно.

Не коммитьте plaintext token, DPAPI ciphertext реального токена, AdminChatId или другие секреты. DPAPI CurrentUser ciphertext нельзя переносить на другую машину или шифровать от имени обычного администратора.

## 6. Безопасный регламент Фазы 6.2 (ObserveOnly)

1. После отдельного разрешения скопировать проверенный пакет в Program Files/ServerStartupOrchestrator.
2. Скопировать целевой шаблон в ProgramData/ServerStartupOrchestrator/ServerStartupOrchestrator.ini (UTF-8 без BOM), предварительно проверив значения по утверждённой процедуре.
3. Перед регистрацией службы проверить DryRun=true, ActionsEnabled=false, ActionPolicy=ObserveOnly у всех 15 компонентов, имена служб, порты, SQL endpoint и Gitea URL.
4. При подключении Telegram выполнить однократную LocalSystem DPAPI-настройку по разделу 5 и проверить числовой AdminChatId и AllowedUserIds.
5. Подготовить State/Notifications/Logs и проверить NTFS ACL.
6. Зарегистрировать службу с типом запуска Automatic и учётной записью LocalSystem только после отдельного подтверждения установки.
7. Запустить службу только в ObserveOnly после проверки конфигурации и наличия backup/rollback-процедуры.
8. Не включать восстановительные SCM-действия в Фазе 6.2. Для этого требуется отдельное решение после анализа 3–5 дней наблюдения.

## 7. Обновление программы без повторного ввода Telegram-реквизитов

При каждом обновлении заменяются только файлы публикации. Существующий INI в ProgramData, State/maintenance-state.json, recovery-state.json и Notifications не удаляются и не перезаписываются. После замены файлов служба перезапускается только в рамках отдельно согласованной процедуры обновления.

DPAPI ciphertext остаётся действительным, пока служба запускается под тем же LocalSystem на том же сервере и используется исходный пользовательский профиль DPAPI.

## 8. Граница полномочий

Успешные CI, локальная сборка, публикация и smoke/config tests не являются разрешением на подключение к Production, копирование файлов, регистрацию/запуск службы или изменение служб Windows. Эти операции выполняются только после отдельного явного согласования.
