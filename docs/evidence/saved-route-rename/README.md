# Переименование сохранённого маршрута

Проверена актуальная `origin/main` `0db2d38077c74d8f2cd0a6cb27f5c2851ffb3ec3`: экран `SavedRoutesView` предлагал только открытие и удаление. Переименование добавлено в общий экран Avalonia, используемый Desktop/Windows и Android.

`ISavedRouteStore.Rename` находит существующую запись по ID и заменяет только `Name`, используя прежнее атомарное сохранение. Схема и текущая версия формата не повышались; файлы v1 и v2 читаются прежним reader. При записи старого v1 используется существующий writer v2, как при добавлении/удалении. Неизвестный ID и повреждённый файл отклоняются; неудачная запись сохраняет прежний файл. В UI можно повторить сохранение после ошибки. Имя необязательно: пустое/пробельное имя возвращает прежнее представление с датой. Отмена не обращается к хранилищу.

## Проверка через обычный Desktop entry point

Linux Cloud, .NET SDK 8.0.427, Release build. Штатный `CableRoutePlanner.Desktop.dll`, встроенный настоящий пакет Минска. Координаты введены через «Внести координаты»: `53.9409,27.4977` → `53.9424,27.4991`. Получен маршрут через мост, 2 точки, 1 вариант, 190,4 м 2D / 191,6 м по поверхности. Запись создана кнопкой «Сохранить маршрут» с именем `minsk bridge`.

1. «Сохранённые» → «Переименовать»: текущее имя отображается в поле. [Снимок редактора](desktop-editor.png).
2. Введено `draft`, нажата «Отмена»: список не изменился, `cmp` подтвердил побайтное равенство файла до и после.
3. Подтверждено `bridge renamed`: имя немедленно появилось в списке. [После сохранения](desktop-renamed.png). Полное сравнение разобранного JSON до/после подтвердило изменение только `Routes[0].Name`, с прежним ID, временем, точками, геометрией, параметрами, вариантами, метриками и профилем высот.
4. Процесс закрыт и запущен заново, открыт раздел «Сохранённые»: [имя после перезапуска](desktop-after-restart.png).
5. Имя очищено и сохранено: [прежний вид без названия](desktop-cleared.png). Повторное полное сравнение JSON подтвердило только `Name=""`; кнопка «Открыть» вернула маршрут на карту и профиль высот.

Снимки — Linux Desktop, не Android/Windows. Использована локальная конфигурация Fontconfig с системным DejaVu Sans: установленный в Cloud шрифт WOFF2 по умолчанию не отрисовывал текст в этом native runtime. Исходники и настройки шрифтов приложения не менялись. Ввод в живом запуске выполнялся фокусировкой элементов и клавиатурой; мышь и raw touch дополнительно проверены headless-тестом ниже.

## Автоматизированные регрессии

| Requirement | Evidence |
| --- | --- |
| Действие в списке, текущее имя, отмена, подтверждение, немедленное обновление, перезапуск и очистка; 360×640 touch / 1280×850 mouse | `ListRenamePrefillsCancelsPersistsAndClearsThroughPointerInput` |
| Меняется только имя выбранной записи; остальные поля, другая запись и порядок сохраняются; null/empty/whitespace/Unicode | `RenameChangesOnlyTheSelectedNameAcrossRestart` |
| Старый файл v1 без Name открывается после переименования | `LegacyRecordWithoutNameCanBeRenamedAndOpened` |
| Неизвестный ID не создаёт запись | `RenameOfMissingRecordDoesNotCreateOrReplaceAnything` |
| Неудачная запись и повреждённый файл сохраняются | `FailedMutationKeepsTheExistingFileAndRecords` (`rename`), `InvalidStorageIsReportedWithoutOverwritingIt` |
| Переименование и удаление не подтверждаются одновременно; отмена сбрасывает черновик | `RenameAndDeletePromptsAreExclusiveAndCancelDiscardsDraft` |
| Ошибка сохраняет черновик и прежнюю строку, повторная попытка обновляет имя | `RenameStorageFailureKeepsTheFileListAndDraftAvailableForRetry` |

Целевой прогон `dotnet test tests/CableRoutePlanner.Tests -c Release --no-restore --filter 'FullyQualifiedName~SavedRoute' --logger trx --results-directory artifacts/tests/rename-focused`: **87/87 PASS**, 0 skipped; TRX разобран XML parser, discovery/counts подтверждены.

`tools/check.py lint` — **PASS**, включая локальные AXAML includes, architecture, формат Python, mypy, actionlint, YAML и 136 tooling tests. Официальный Avalonia Docs MCP в окружении недоступен; compiled bindings проверены компилятором Avalonia и поведенческими тестами.

`tools/check.py desktop` — **PASS**, **1051/1051**, 0 skipped; проверены TRX и fresh-run coverage **95,3% line / 88,4% branch** (gate 85/80), Release build с нулём предупреждений, C# format/analyzers и Linux network audit (0 non-loopback calls).

## Android и границы проверки

`tools/check.py android` — **PASS**: Release signed APK, API/build tools 34, JDK 17, workload Android 34.0.43. Проверены встроенные map assets, package/version и отсутствие `INTERNET`; `apksigner verify` подтвердил подпись v1/v2/v3. Тестовый ID `by.cablerouteplanner.renametest` позволяет установку рядом с основным приложением. Используется небольшой встроенный пакет Минска, не вся Беларусь. APK хранится вне Git; ссылка и SHA-256 приведены в PR.

**NOT VERIFIED:** Android device/emulator interaction (в Cloud нет `/dev/kvm`), Android IME/keyboard overlap и физические жесты, Windows GUI/installation. Headless touch и сборка APK не заменяют эти проверки. Изменённый экран общий для обеих платформ.

Дополнительный `pre-commit run --all-files` выполнил desktop command (1051/1051, coverage и network audit PASS) и data PASS. Desktop hook пометил запуск как `files were modified`, поскольку во время него дополнялся этот протокол; код проверка не меняла. Не затронутый изменениями terrain hook: **NOT VERIFIED** — скачивание Chromium заблокировано HTTP 403 `Domain forbidden` (CDN Playwright); CSS lint прошёл. Обычные commit/push hooks запускаются отдельно на окончательном staged diff.
