# Первый запуск полной Беларуси после PR #86

Baseline — `3054886e8fb38840b1eb116ca99a73fb6d5c8029`, уже включающий #86.
Прежние 93× относятся к повторному Linux-пути в другом эксперименте, не к
первому запуску и не к Android. Здесь сравнивается новая чистая установка.

## Что изменилось

Установщик вычисляет SHA-256 по распакованным байтам одновременно с записью,
используя прежний буфер 1 МиБ. Отдельного чтения 2 577 502 208 байт для SHA
после распаковки больше нет. Хеш сравнивается до публикации; ошибки чтения,
записи, flush и отмена прерывают установку с очисткой принадлежащего ей staging.
Перед публикацией FileStream.Flush(true) заставляет ОС обработать отложенные
ошибки записи. Это не гарантирует обнаружение скрытой порчи носителя:
потоковый SHA подтверждает исходные байты, а не повторное чтение с флеш-памяти.

`data/bundled-geodata-integrity.json` — вход компиляции Persistence. Его SHA
не берётся из manifest, assets или установленной записи кеша. Для закреплённого
Release выполнен полный `integrity_check` на полной базе, SHA привязан к этим
точным байтам. Все существующие сборки полной карты в CI дополнительно запускают
`verify_bundled_geodata.py` после split, **до компиляции**, и встраивают результат
проверки фактически собираемого пакета. Неуспешная проверка останавливает job.
После сборки `check_apk_map.py` восстанавливает SQLite из окончательного APK,
проверяет тождество manifest, SHA, порядок/полноту/уникальность частей и выполняет
полный SQLite integrity_check. Это относится к PR, demo и offline-packages.

Только новая распаковка с SHA, известным скомпилированной библиотеке, пропускает
SQLite на устройстве. Неизвестный SHA и неподтверждённый пакет проходят полную
SQLite-проверку. Установленная база без подходящего кеша по-прежнему проходит
SHA и SQLite; повреждение восстанавливается из assets. Старый кеш #86 сохранён.
Ошибки доступа/записи/очистки **самого кеша** теперь только отключают ускорение,
не мешая работать с корректной базой. Ошибки самой базы не подавляются.

Замена базы/manifest, блокировка конкурирующих установщиков, откат публикации,
отмена до публикации и сохранение backup при неуспешном откате остаются прежними.
Геоданные, детализация, маршрутизация и DEM не менялись. Новый ресурс — сотни
байт, потоковый хеш использует постоянную память. Новый формат сжатия,
параллельная распаковка и отложенный DEM не вводились без подтверждённого эффекта.

## Измерения

Пять независимых чистых установок **каждой** версии, по отдельному процессу и
пустому каталогу. Порядок чередуется; кеш файлов ОС не сбрасывался, внешняя
нагрузка shared host не контролируется. [Все сырые результаты](results.json)
содержат стадии, команды, RAM, SHA обеих DLL и повторные запуски.

Debian 13 x64, kernel 6.18.64, AMD EPYC 9V74, квота 4 CPU, RAM около 17,6 ГиБ,
.NET SDK 8.0.427/runtime 8.0.33, Release, Linux overlay filesystem. Использованы
39 gzip-частей одного опубликованного snapshot; SQLite SHA-256
`2e304811624b88bcbd664f7a78d3ee915bb37c5260396b5d7d72ce2dd9f154e6`.
[Полная проверка этих частей до сборки](build-integrity.json) — `ok`.

Время в секундах: **медиана [min–max]**, RAM в МиБ. Медиана суммы посчитана
по полным запускам, поэтому может отличаться от суммы медиан стадий.

| Операция | До | После | Ускорение |
| --- | ---: | ---: | ---: |
| Распаковка и запись | 14,950 [14,494–17,950] | 17,227 [15,975–20,436], включая SHA и disk flush | сравнение включает новую работу |
| SHA-256 | 2,371 [2,279–3,021], отдельное чтение | 1,566 [1,556–1,682], внутри распаковки | отдельное чтение устранено |
| SQLite integrity_check | 3,121 [3,034–3,888] | 0 [0–0], проверенный при сборке SHA | проход перенесён в сборку |
| Создание репозитория | 0,0277 [0,0251–0,0287] | 0,0390 [0,0312–0,0412] | заметного выигрыша нет |
| Подготовка DEM | не измерена | не измерена | нет данных |
| Полная подготовка карты до отображения | не измерена | не измерена | нет данных |
| **Установка геоданных + репозиторий** | **21,685 [20,048–23,825]** | **17,324 [16,067–20,536]** | **1,25×; −20,1%** |
| Пиковая RAM процесса | 69,96 [69,59–70,12] | 68,27 [67,98–68,46] | роста нет в этом замере |
| Повторная подготовка + репозиторий | 0,0838 [0,0814–0,0874] | 0,0858 [0,0830–0,0958] | быстрый путь #86 сохранён |

SHA после нельзя второй раз прибавлять к времени распаковки. Базовая
распаковка измерена по границам progress исходного установщика; текущая —
Stopwatch вокруг распаковки, записи и Flush(true). Репозиторий измеряется
отдельно. Запуск dotnet-процесса, APK install, DEM, Avalonia и рисование не входят
в сумму. Основное оставшееся узкое место — gzip и запись. Полное отсутствие
SQLite-прохода проверено в каждом after stdout; это не вывод из общего времени.

Локальная подготовка DEM не выполнена: прокси отклонил закреплённый источник
Copernicus (403). Скачивание прежнего полного APK из Actions для извлечения
существующего DEM также отклонено хранилищем артефактов. Ограничения не обходились.
На машине отсутствует `/dev/kvm`, физического Android нет. Поэтому времени до
полной готовности карты **на Android** и результатов Android A/B здесь нет.
Доступные CI/emulator результаты следует учитывать отдельно от Linux и телефона.

## Буфер и дальнейшие оптимизации

Отдельный компонентный probe повторяет последовательное чтение GZipStream,
запись, SHA-256 и Flush(true) на тех же 39 полных частях. Два прохода,
во втором порядок размеров обратный. [Сырые значения](buffer-results.json),
[исходник probe](buffer-probe.cs.txt). Это не новая серия установки и не Android.

| Буфер, КиБ | Первый проход, с | Второй проход, с |
| --- | ---: | ---: |
| 64 | 19.113 | 18.774 |
| 128 | 16.437 | 18.590 |
| 256 | 17.505 | 17.949 |
| 1024 | 17.948 | 17.225 |
| 4096 | 16.900 | 17.125 |

Разброс не позволяет выбрать устойчиво лучший размер относительно текущего
1 МиБ; увеличивать буфер до 4 МиБ оснований нет. Probe можно собрать вне репо
обычным временным net8.0 console project, передав `ASSETS BUFFER_BYTES OUTPUT`.

Прежние [gzip-измерения проекта](../../ci-performance.md) уже показывают
компромисс уровня 6 и ограниченного параллелизма подготовки. Новый codec потребовал
бы новой зависимости и повторной проверки APK/Windows 7; подтверждённого выигрыша
здесь нет. Распараллеливание распаковки потребовало бы упорядочить общий SHA и
запись частей; не внедрено без измеримого эффекта. DEM уже проверяет установленные
шарды лениво при открытии для маршрута; менять эту схему без полной проверки
исходных DEM и Android-измерений оснований нет. Отложенная инициализация остаётся
возможностью дальнейшего исследования после измерения новых стадий на устройстве.

## Размер APK и внешний ZIP-слой

[Контроль APK-size](apk-size.json): baseline `3054886…` и runtime-изменения
`c8c6cda…` собраны одним SDK 8.0.427 / Android workload 34.0.43 / JDK 17,
с одинаковыми app ID, versionCode, ключом и полными assets закреплённой Беларуси.
Обе базы восстановлены из APK и проверены SHA/SQLite. Обе **локальные** сборки
без DEM; это проверка размера кода/ресурса, не пользовательский полный DEM APK
и не Android runtime benchmark. Размер **1 280 000 791 → 1 280 004 887 байт**:
**+4096 байт, +0,00032%**. Геоданные не уменьшались.

Gzip-части также deflate-сжаты ZIP-контейнером APK: 1 211 632 464 gzip-байта
занимают 1 209 948 455 байт. Проверен кандидат устранить этот внешний слой.
Из одного APK потоково создан второй контейнер с теми же Data entries, но
`zipfile.ZIP_STORED`. [Probe](container-probe.cs.txt) открывает оба контейнера
через .NET ZipArchive и вызывает **реальный BundledGeodataInstaller**, пять
чередующихся пар с чистым каталогом на процесс, тот же SHA `2e304811…`.
[Сырые результаты](container-results.json). Native Android AssetManager этим
экспериментом не измерялся.

| Вариант | Wall, медиана [min–max], с | CPU, медиана [min–max], с |
| --- | ---: | ---: |
| Deflated gzip entries | 20,881 [18,710–22,403] | 30,790 [27,850–32,860] |
| Stored gzip entries | 19,721 [18,980–24,895] | 28,920 [28,380–36,360] |

В трёх из пяти пар stored не ускорял wall; эффект нестабилен относительно шума
shared host. Увеличивать APK примерно на 1,7 МБ без надёжного выигрыша времени
оснований нет. Настройки упаковки оставлены прежними. Для воспроизведения probe
создать временный net8.0 console project с ProjectReference на Persistence;
параметры — `APK_OR_STORED_ZIP EMPTY_INSTALL_DIRECTORY`. Stored-версия создаётся
ZipFile с `compression=ZIP_STORED`, копированием каждого `assets/Data/` entry
блоками 1 МиБ; byte content не изменяется.

## Воспроизведение

1. Получить закреплённые файлы `prepared.files` из `belarus.lock.json` штатным
   `country_data.download`; проверить `country_data.validate(lock, path,
   lock['prepared']['key'])`. Это опубликованный snapshot, а не rebuild текущего
   импортера. SHA gzip: `fb9d956e69c0011707e8c7a0ccab30c67d50e9b79eb8dbca2fe3e30caa3aa2ae`.
2. Выполнить `python3 tools/split_android_map.py SOURCE ASSETS`. Получаются
   прежние 39 частей (64 МиБ распакованных данных на часть).
3. Собрать Verify baseline в отдельном worktree на указанном SHA. Для измерения
   фаз и RAM скопировать в baseline **только** текущий `StartupBenchmark.cs`;
   Persistence остаётся исходной. Собрать текущий Verify с проверенной identity.
4. Запустить:

   ```sh
   python3 tools/verify_bundled_geodata.py ASSETS --output data/bundled-geodata-integrity.json
   dotnet build tools/CableRoutePlanner.Verify -c Release -p:RestoreLockedMode=true
   python3 tools/benchmark_first_install.py ASSETS BASELINE_VERIFY_DLL CURRENT_VERIFY_DLL OUTPUT --repeats 5
   ```

Скрипт создаёт отдельный пустой каталог на каждый процесс, чередует before/after,
удаляет установку после записи результатов, сохраняет JSON и stdout каждого
прогона. Дополнительный новый процесс проверяет повторный запуск каждой
установки. `ci:first-install-benchmark` запускает тот же эксперимент в существующем
CI на общем подтверждённом полном входе. `ci:performance-benchmark` дополнительно
выполняет прежнюю gzip-матрицу; повторная проверка старта не требует её повторять.
Если в assets присутствует tiled или single-file DEM, новый измерительный CLI
устанавливает его перед геоданными теми же компонентами, что Android, и отдельно
записывает `demMs` и `dataTotalMs`. Отсутствующий DEM остаётся null/неизмеренным,
не нулём. Сохранённая выше локальная серия не содержит DEM. Текущая CI-серия
может использовать другой подготовленный snapshot из актуального main; внутри
серии обе DLL обязаны получать одни и те же байты.

## Проверка физического Android

Использовать точный Belarus APK из успешного PR workflow, сверить SHA256SUMS и
`map-integrity.json`. Для первой установки каждый раз очистить данные **тестового
preview-приложения** (это удаляет его сохранённые маршруты); не очищать основное
приложение с рабочими данными. Отключить сеть, записать модель, SoC, Android,
свободное место, температуру/питание, SHA APK и состояние файлового кеша ОС.

Для baseline взять полный APK #86, для новой версии — APK этого PR. Проверить
одинаковые SHA базы и DEM; если CI пересобрал другие байты, такой тест нельзя
называть изолированным A/B. Чередовать версии, минимум пять чистых установок
каждой. Штатный `tools/android_smoke.py --apk FILE --package PREVIEW_ID --output
DIR --launches 2 --full-map --wait-map-ready` проверяет реальный launcher Activity,
process-scoped готовность тайлов, screenshot, crash buffer и повторный запуск.
Перед каждым независимым первым запуском выполнить `adb shell pm clear ID`.

Logcat содержит стадии `CRP_GEODATA_VALIDATION`: `stream-sha256` (время внутри
AppendData), `extract-write-sha256` (распаковка, запись, SHA и flush вместе),
`sqlite-integrity source=build-verified` либо фактическую SQLite-проверку.
`CRP_STARTUP` показывает DEM, установку, общую подготовку данных, создание
репозитория, shell и первую выдачу features. `CRP_OFFLINE_MAP_READY` означает
готовые features тайла; это не аппаратный timestamp первого нарисованного кадра.
В smoke report `startup_timings` содержит разобранные этапы из process-scoped
logcat. `screenshot_capture_start_seconds` / `screenshot_capture_end_seconds`
задают отдельный интервал захвата PNG после marker; это не первый кадр карты.
Для времени от нажатия иконки до видимой полностью работающей карты дополнительно
сохранить screen recording/Perfetto и проверить панорамирование, масштабирование,
офлайн-маршрут с высотами. Физический телефон нельзя заменить Linux-цифрами.

## Автоматические регрессии и preflight

Финальная группа установщика: **42/42 PASS**, TRX разобран XML parser, skipped=0.
Весь C# desktop suite: **1080/1080 PASS**, skipped=0. Coverage **95,3% line /
88,5% branch**, gate 85/80 пройден; Release без предупреждений. Проверка
автономности Verify: внешних сетевых обращений нет.

| Requirement | Evidence |
| --- | --- |
| Первая установка plain/gzip | `PlainAndGzipAssetsPublishReadablePackages` |
| SHA на границах буферов и ошибочный digest | `StreamingHashMatchesIndependentDigestAcrossBuffers`, `StreamingHashRejectsIncorrectDigest` |
| Многокомпонентный пакет, повреждённая/отсутствующая часть и восстановление | `MissingOrCorruptChunkPreservesReadablePackageAndRetryRepairsIt` |
| Повреждённый gzip и SQLite с правильным SHA | `InvalidGzipPreservesReadablePackage`, `MatchingChecksumDoesNotPermitInvalidSqlite` |
| Неподтверждённый пакет не разрешает пропуск SQLite своим флагом | `SelfReportedIntegrityCannotAuthorizeUnverifiedSqlite` |
| Ошибки записи, включая имитацию исчерпания места, и отложенного flush | `StreamingCopyPropagatesWriteAndFlushFailures` |
| Прерывание чистой/частичной установки и повторная попытка | `FirstInstallationCancellationCanBeRetried`, `CancellationAfterPartialExtractionAllowsCleanRetry`, `AssetReadFailureLeavesNoPackageAndAllowsRetry` |
| Атомарная публикация, откат, конкуренция | `ManifestPublicationFailureRestoresPreviousDatabase`, `FailedPublicationKeepsTheInstalledPackageReadable`, `ParallelInstallationsAndCancelledWaiterDoNotShareTemporaryFiles` |
| Повторный запуск без чтения базы (#86) | `VerifiedPackageReopensWithoutReadingDatabaseContents` плюс 10 новых процессов repeat в benchmark |
| Необязательный кеш | `UnwritableReceiptDoesNotPreventInstallationOrRepeatLaunch`, `UnreadableReceiptFallsBackToDatabaseValidation` |
| Проверка build identity и точных APK-байтов | `test_plain_gzip_and_fragmented_packages_bind_integrity_to_same_digest`, `test_correct_checksum_for_invalid_sqlite_cannot_create_trust`, `test_verifies_sqlite_from_actual_apk_in_canonical_chunk_order`, `test_matching_checksum_cannot_authorize_invalid_sqlite_in_apk` |

[Парная проверка дефекта необязательного кеша](receipt-regression.json) использует
одну финальную тестовую сборку: исходная Persistence из baseline даёт **2 FAIL**,
исправленная — **2 PASS**. Исключения не проверяются по локализованному тексту.
Ошибки нехватки места в unit-тесте инъецируются в write/flush как IOException с
кодом storage exhausted; реальное заполнение накопителя телефона не проверялось.

`tools/check.py lint` — PASS (145 tooling tests, Ruff, mypy, actionlint,
архитектура); `desktop` — PASS; `data` — PASS (291 тест подготовки, воспроизводимый
Minsk rebuild); pre-push Android hook — PASS (Release APK, assets/версия и отсутствие
INTERNET). Полный pre-commit all-files запуск прошёл source/desktop/data; отсутствовавший
origin/main загружен и changelog gate отдельно перепроверен — PASS. Terrain gate
локально NOT VERIFIED: загрузка штатного Chromium запрещена прокси (403). Сначала
all-files также обнаружил недоступный домашний npm cache; после переноса cache в
workspace это ограничение устранено, сетевой запрет Chromium остаётся.

Windows 7 x86 runtime, физический Android, реальная нехватка места/остановка
питания и полный экранный A/B на Android — NOT VERIFIED локально. Статус
платформенного CI и ссылка на полный APK публикуются в описании draft PR.
