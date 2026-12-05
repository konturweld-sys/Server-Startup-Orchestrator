# Сборка и развёртывание Server Startup Orchestrator

## 1. Требования к среде сборки и политика SDK

- Базовая версия SDK закреплена в корневом global.json: version 10.0.100.
- Политика rollForward: latestFeature.
- Локальная сборка подтверждена на .NET SDK 10.0.100.
- GitHub Actions использует SDK 10.0.x на ubuntu-latest и windows-latest.
- SDK и Visual Studio устанавливаются только на рабочую станцию. Self-contained пакет не требует .NET Runtime на целевом сервере.

## 2. Проверка и автономная публикация (win-x64)

Перед подготовкой релизного пакета выполняются Core assertions и автономная публикация Worker Service. Обновления runtime безопасности включаются в последующие перепубликации приложения.

~~~powershell
dotnet run --project tests/ServerStartupOrchestrator.Core.Tests/ServerStartupOrchestrator.Core.Tests.csproj -c Release

dotnet publish src/ServerStartupOrchestrator.Worker/ServerStartupOrchestrator.Worker.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o .\publish\win-x64

.\publish\win-x64\ServerStartupOrchestrator.Worker.exe --smoke-test
~~~

Проверка конфигурации выполняется отдельно с копией целевого шаблона и временными тестовыми значениями. Не используйте реальный Telegram token, AdminChatId или производственные секреты. Плейсхолдеры заменяются тестовыми значениями до семантической валидации. Проверка DPAPI расшифрования должна использовать тестовый ciphertext в тестовом контексте, не Production.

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

- State — транзакционное хранилище RecoveryStateSnapshot (schema v2).
- Notifications — постоянный файловый Outbox Telegram.
- Logs — резерв под файловые логи; в Stage 6.2 FileLogEnabled=false, используется Windows Event Log.

Доступ ограничивается отключением наследования и выдачей FullControl только для NT AUTHORITY/SYSTEM и BUILTIN/Administrators. ACL проверяются до запуска службы; ACL существующих каталогов приложений не изменяются.

## 5. Шифрование токена Telegram (DPAPI)

OrchestratorWorker расшифровывает EncryptedBotToken с областью защиты DataProtectionScope.CurrentUser.

Для Фазы 6.2 служба планируется под NT AUTHORITY/SYSTEM (LocalSystem). Поэтому финальный DPAPI ciphertext должен быть создан строго в контексте LocalSystem непосредственно на целевом сервере. Шифротекст обычного администратора служба LocalSystem расшифровать не сможет. До отдельного разрешения на производственные действия не подключайтесь к серверу для создания токена.

В репозитории хранятся только плейсхолдеры. Не коммитьте plaintext token, DPAPI ciphertext реального токена, AdminChatId или другие секреты.

## 6. Безопасный регламент Фазы 6.2 (ObserveOnly)

1. После отдельного разрешения скопировать проверенный ServerStartupOrchestrator.Worker.exe в Program Files/ServerStartupOrchestrator.
2. Скопировать целевой шаблон в ProgramData/ServerStartupOrchestrator/ServerStartupOrchestrator.ini (UTF-8 без BOM), предварительно заполнив значения по утверждённой процедуре.
3. Перед регистрацией службы проверить DryRun=true, ActionsEnabled=false, ActionPolicy=ObserveOnly у всех 15 компонентов, имена служб, порты, SQL endpoint и Gitea URL.
4. Проверить LocalSystem DPAPI ciphertext и числовой Telegram AdminChatId, если Telegram включён.
5. Подготовить State/Notifications/Logs и проверить NTFS ACL.
6. Зарегистрировать службу с типом запуска Automatic и учётной записью LocalSystem только после отдельного подтверждения установки.
7. Запустить службу только в ObserveOnly после проверки конфигурации и наличия backup/rollback-процедуры.
8. Не включать восстановительные SCM-действия в Фазе 6.2. Для этого требуется отдельное решение после анализа 3–5 дней наблюдения.

## 7. Граница полномочий

Успешные CI, локальная сборка, публикация и smoke/config tests не являются разрешением на подключение к Production, копирование файлов, регистрацию/запуск службы или изменение служб Windows. Эти операции выполняются только после отдельного явного согласования.
