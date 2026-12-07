# Переименование сохранённого маршрута

Проверена актуальная `origin/main` `0db2d38077c74d8f2cd0a6cb27f5c2851ffb3ec3`: экран `SavedRoutesView` предлагал только открытие и удаление. Переименование добавлено в общий экран Avalonia, используемый Desktop/Windows и Android.

`ISavedRouteStore.Rename` находит существующую запись по ID и заменяет `Name` и служебную `NameRevision`, используя прежнее атомарное сохранение. Геометрия, точки, варианты, параметры и метрики не меняются. Схема и текущая версия формата не повышались; файлы v1 и v2 читаются прежним reader. При записи старого v1 используется существующий writer v2, как при добавлении/удалении. Неизвестный ID и повреждённый файл отклоняются; неудачная запись сохраняет прежний файл. В UI можно повторить сохранение после ошибки. Имя необязательно: пустое/пробельное имя возвращает прежнее представление с датой. Отмена не обращается к хранилищу.

## Первичная проверка через обычный Desktop entry point (до исправления P2)

Linux Cloud, .NET SDK 8.0.427, Release build. Штатный `CableRoutePlanner.Desktop.dll`, встроенный настоящий пакет Минска. Координаты введены через «Внести координаты»: `53.9409,27.4977` → `53.9424,27.4991`. Получен маршрут через мост, 2 точки, 1 вариант, 190,4 м 2D / 191,6 м по поверхности. Запись создана кнопкой «Сохранить маршрут» с именем `minsk bridge`.

1. «Сохранённые» → «Переименовать»: текущее имя отображается в поле. [Снимок редактора](desktop-editor.jpg).
2. Введено `draft`, нажата «Отмена»: список не изменился, `cmp` подтвердил побайтное равенство файла до и после.
3. Подтверждено `bridge renamed`: имя немедленно появилось в списке. [После сохранения](desktop-renamed.jpg). Полное сравнение разобранного JSON до/после подтвердило изменение только `Routes[0].Name`, с прежним ID, временем, точками, геометрией, параметрами, вариантами, метриками и профилем высот.
4. Процесс закрыт и запущен заново, открыт раздел «Сохранённые»: [имя после перезапуска](desktop-after-restart.jpg).
5. Имя очищено и сохранено: [прежний вид без названия](desktop-cleared.jpg). Повторное полное сравнение JSON подтвердило только `Name=""`; кнопка «Открыть» вернула маршрут на карту и профиль высот.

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

Первичная проверка до P2: `tools/check.py desktop` — **PASS**, **1051/1051**, 0 skipped; проверены TRX и fresh-run coverage **95,3% line / 88,4% branch** (gate 85/80), Release build с нулём предупреждений, C# format/analyzers и Linux network audit (0 non-loopback calls).

## Android и границы проверки

`tools/check.py android` — **PASS**: Release signed APK, API/build tools 34, JDK 17, workload Android 34.0.43. Проверены встроенные map assets, package/version и отсутствие `INTERNET`; `apksigner verify` подтвердил подпись v1/v2/v3. Тестовый ID `by.cablerouteplanner.renametest` позволяет установку рядом с основным приложением. Используется небольшой встроенный пакет Минска, не вся Беларусь. APK хранится вне Git; ссылка и SHA-256 приведены в PR.

**NOT VERIFIED:** Android device/emulator interaction (в Cloud нет `/dev/kvm`), Android IME/keyboard overlap и физические жесты, Windows GUI/installation. Headless touch и сборка APK не заменяют эти проверки. Изменённый экран общий для обеих платформ.

Дополнительный `pre-commit run --all-files` выполнил desktop command (1051/1051, coverage и network audit PASS) и data PASS. Desktop hook пометил запуск как `files were modified`, поскольку во время него дополнялся этот протокол; код проверка не меняла. Не затронутый изменениями terrain hook: **NOT VERIFIED** — скачивание Chromium заблокировано HTTP 403 `Domain forbidden` (CDN Playwright); CSS lint прошёл. Обычные commit/push hooks запускаются отдельно на окончательном staged diff.

## P2: конфликт двух процессов

В исходном `cd4a5c9` ожидаемая ревизия отсутствовала: A открывает редактор, B меняет имя, затем сохранение A молча затирает B. Регрессия `StaleNameDraftKeepsTheOtherWindowNameAndRequiresExplicitRetry` дала **RED (1 failed)** на исходной реализации по сравнению файла после сохранения A.

Теперь необязательное поле `SavedRoute.NameRevision` хранит GUID ревизии имени. Старые v1/v2 без поля читаются как `Guid.Empty`; новая успешная запись имени создаёт новую ревизию, даже при возврате прежнего текста. Схема формата не повышена. При открытии редактора читаются актуальные имя/ревизия и обновляется выбранная строка списка. `Rename(id, name, expectedNameRevision)` возвращает типизированный результат с актуальным снимком. При несовпадении файл не записывается.

Все три операции `Add`, `Rename`, `Delete` берут один кратковременный `FileStream(..., FileShare.None)` на стабильном sidecar `saved-routes.json.lock` **до чтения**, сохраняя владение до проверки и атомарной замены JSON. Это защита одного файла, без глобального lock manager, ожиданий UI, повторов или изменения семантики удаления по ID. Занятое хранилище сообщает I/O-ошибку; пользовательский черновик остаётся в поле для повтора. Sidecar не удаляется: удаление открытого inode позволило бы второму писателю захватить другой файл. Закрытие дескриптора, включая завершение процесса, освобождает владение. Читатели допускают `FileShare.Delete`, чтобы не мешать атомарной замене на Windows; действующий BOM-aware reader сохранён. [Контракт FileShare](https://learn.microsoft.com/en-us/dotnet/api/system.io.fileshare?view=net-8.0).

При конфликте редактор остаётся открыт с черновиком A, список показывает текущее имя B. Сообщение объясняет, что повторное «Сохранить название» заменит текущее имя текстом из поля. «Отмена» сохраняет имя B. Повторная попытка использует показанную ревизию и снова проверяет её под защитой записи, поэтому ещё одно изменение B также не теряется. Параллельное удаление не воссоздаёт маршрут.

### Два штатных Desktop-процесса

На одном изолированном каталоге данных запущены два независимых `CableRoutePlanner.Desktop.dll`, PID 23275 и 23328, через обычный entry point. Использован прежний реальный расчёт встроенного Минска; исходное имя `Shared route`, legacy-файл без `NameRevision`.

1. A открыл редактор и ввёл `a draft`, не сохраняя.
2. B в своём окне сохранил `b saved`; JSON получил новую `NameRevision`.
3. A нажал «Сохранить название»: [живой снимок конфликта](desktop-concurrent-conflict.jpg). Поле содержит `a draft`, строка — `b saved`, сообщение объясняет результат и явный повтор.
4. `cmp` подтвердил: файл после попытки A **побайтно равен** файлу после B. Полное сравнение с исходным расчётом подтвердило изменение только `Name` и `NameRevision`; ID, дата, точки, варианты, геометрия, параметры, метрики и профиль высот сохранены.

Это Linux Desktop, не Android/Windows. Автоматизированные проверки ниже дополняют живой UI-сценарий.

| Requirement | Evidence |
| --- | --- |
| Старый черновик не затирает B, видны оба текста, сохранение требует явного повтора | `StaleNameDraftKeepsTheOtherWindowNameAndRequiresExplicitRetry` — RED на старом коде → GREEN |
| Актуальное имя при открытии, отмена конфликта, удаление без воссоздания | `OpeningUsesTheCurrentNameAndCancellingAConflictKeepsIt` |
| Изменение имени туда и обратно всё равно отвергает устаревшую ревизию | `IndependentStoresRejectStaleRevisionEvenWhenTheNameChangesBack` |
| Добавление/удаление другой записи не теряется и не создаёт ложный конфликт | `UnrelatedAdditionAndDeletionDoNotConflictWithOrLoseARename` |
| Межпроцессное соблюдение защиты всеми тремя операциями | `IndependentProcessHonorsTheMutationGuardAndRejectsAStaleRename`: отдельный `dotnet vstest` процесс; родитель удерживает sidecar, дочерний проверяет I/O-отказ Add/Rename/Delete и доступность чтения, после освобождения успешно сохраняет; родитель отвергает старую ревизию. Свежий TRX дочернего процесса обязан содержать ровно один успешно выполненный тест. |

Целевой прогон после P2: `dotnet test tests/CableRoutePlanner.Tests -c Release --no-restore --filter 'FullyQualifiedName~SavedRoute' --logger trx` — **92/92 PASS**. Включены прежние ordinary/optional/legacy/error cases. Окончательные полный gate, SHA, CI и новый APK приведены в PR #85; исходный APK `55436d8` исправления P2 не содержит.

## P2: повторная вставка того же ID

`Add` теперь всегда назначает новую `NameRevision`, независимо от переданного значения. Это не позволяет старому черновику пережить удаление и повторную вставку того же ID. [Точечный протокол red/green для пустой и непустой R](add-revision.md). UI не менялся.
