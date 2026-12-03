# Офлайн-поиск места

Независимый срез раздела 3 [плана #77](https://github.com/Volodya1000/maps/blob/f20158d7d28c36ba3e214775646115cb4b675250/docs/superpowers/plans/2026-12-03-post-demo-maps.md#3-офлайн-поиск-места), база `8cf77fd75f8253858acbe6bdc3621390a4313eb5`. Полная доставка и проверки устройств соответствуют разделу 5 того же плана. Ветка начинается от main, без дорожных изменений и без изменения поведения маршрутизации.

## Что реализовано

Необязательный индекс `search_metadata/version=1`, `search_places`, `search_tokens` находится в той же SQLite. Версия схемы карты не повышается. Реальный reader проверяет таблицы, столбцы, версию и порядок двух B-tree; манифест сам по себе не включает поиск. В комплектном прежнем минском пакете индекса нет: карта и маршруты доступны, поиск объясняет отсутствие индекса. Новые пакеты получают его при обычной подготовке, а файл генератора входит в ключ кеша страны.

Индекс содержит только реально отмеченные населённые пункты, именованные улицы и адреса с номером. Никакой интерполяции домов и внешних геокодеров. Названия и фактические языковые варианты сохраняются; контекст берётся из `addr:*` или содержащего отмеченного населённого пункта, без угадывания ближайшего города. Для улицы без известного контекста уточнение по городу может не дать результата. Связанные участки одной улицы объединяются, раздельные одноимённые улицы сохраняются. Слишком большие группы сохраняют исходные участки: предел 2 048 строк/8 MiB геометрии группы.

Пустой запрос ничего не перечисляет. Пределы ввода 160 символов/12 токенов; не более 100 кандидатов для ранжирования и 20 результатов, WKB читается только для выдачи, до 8 MiB на объект. SQLite использует B-tree токенов и обратный индекс по объекту; FTS и новые платформенные зависимости не нужны. Контекст применяется до ограничения кандидатов. Точный номер дома имеет отдельный типизированный ключ: например, номер 8 на улице «8 Марта» поступает до общего лимита, независимо от числа более ранних домов с числовым токеном улицы. Точные дом/литера, собственное имя и совпадения полных токенов выше префиксов. Равенства имеют стабильный порядок. Нормализуются регистр, NFC, ё/е, ул./вул./улица/вуліца, №/# и корпус; 12, 12А, 12/1 различаются. После полного отсутствия обычных совпадений допустима одна правка одного слова длиной 6–24 буквы BY/RU/Latin: до 2 048 детерминированных вариантов, пакетами по 400 индексных равенств. Номера не исправляются. Две опечатки и произвольная транслитерация не поддержаны.

Быстрый ввод, очистка, закрытие, Escape, Android back и деактивация отменяют поиск. Даже игнорирующий отмену поздний ответ/ошибка не меняет экран. Выбор вписывает геометрию и выделяет её отдельным слоем, сохраняя маршрутные точки. Размер охвата рассчитывается в повёрнутых экранных осях; текущий угол камеры сохраняется. Фокус использует фактически отображаемую WKB-геометрию и маркер, а не доверяет сохранённым bounds. Проверяются экранные координаты после действующего offline limiter и после применения камеры. Если первоначальный охват у границы пакета сдвинут limiter, поиск сохраняет проверенный обзор пакета и выполняет до 32 ограниченных уточнений, оставляя только целиком помещающийся вариант. Общий limiter, его покрытие и обычные жесты не изменены. Объект/маркер вне пакета или невозможный охват при действующем ограничении камеры очищает выделение, возвращает поиск с явным сообщением; маршрут и прежняя камера сохраняются. До первой разметки сохраняется только последний запрос фокуса; очистка его отменяет, а после успешного фокуса дальнейшее изменение размеров не возвращает камеру к результату. Для площади берётся внутренняя репрезентативная точка с учётом вогнутости и отверстий; для улицы — точка на линии; вход здания используется только при общей исходной вершине контура. Рядом с расстоянием подписан ориентир.

Открытие поиска не запрашивает разрешение GPS. Дистанция `≈ … м по прямой` появляется только для поддержанного Android-провайдера с включённой геолокацией, разрешением, включённым системным GPS и fresh fix не старше 30 секунд. При null/отказе/выключении/просрочке/будущем timestamp она скрыта; возраст повторно проверяется каждую секунду. На Desktop без провайдера дистанций нет.

## Измерения и границы

Парное воспроизведение существующего открытого минского OSM-снимка и прежних bounds: прежний генератор из базы и текущий, без загрузки данных. Оба сохранили **2 120 terrain features**. Индекс первоначального head `43c36c73`: **600 домов, 49 улиц**, 1 764 токена, включая 95 ключей собственного имени. Фикстура ограничена районом и не содержит полного набора населённых пунктов. Итоговые байты полной страны проверяются отдельно. Сырые [агрегаты замера](fixture-metrics.json) относятся к стадии после добавления собственных имён; финальные исправления area=no проверены отдельно регрессиями.

| Метрика | База | Поиск | Ограничение вывода |
| --- | ---: | ---: | --- |
| SQLite, байт | 684 032 | 1 077 248 | +393 216 / **57,49%**, выше предложенных 10% |
| gzip level 6, байт | 355 675 | 515 405 | +159 730 / **44,91%**; ZIP/APK overhead отдельно |
| Сборка, секунды | 2,533 | 6,555 | Ранний парный прогон до ключей имён; параллельно шли проверки |
| Пик RSS генератора, KiB | 148 036 | 198 612 | Ранний прогон до ключей имён |

Эта пара **+57,49% raw / +44,91% gzip относится только к малому минскому фрагменту на `43c36c73`**. После исправления точного номера тот же фрагмент с 596 типизированными ключами занимает **1 085 440 байт raw / 522 469 байт gzip**: ещё +8 192 / +7 064 байта к `43c36c73`, либо **+58,68% raw / +46,90% gzip** к той же legacy-базе. Это точечное добавление в существующие B-tree без смены схемы карты. Национальные размеры и задержки не измерены.

Предложенный бюджет +10% **не выполнен на этом малом фрагменте**. Необязательные POI не добавлены; оставлены адресный минимум и его реальные варианты. Пропорцию страны нельзя вывести из минского фрагмента. Нужна отдельная проверка бюджета перед принятием размера для выпуска.

В Linux Verify на заново построенном публичном минском пакете: 248 смешанных запросов, первый в процессе 85,48 мс; последующие p50 1,110 мс, p95 7,761 мс; 42 879 840 байт суммарных аллокаций, включая JSON-проекции отчёта, пик working set процесса 66 936 832 байта. При параллельной сборке было 219,02 / 2,59 / 36,63 мс и 71 307 264 байта пика. Состояние файлового кеша ОС не контролировалось: первый запрос не является доказанным холодным дисковым чтением. Это не Android-замер и не гарантия p95 на телефоне или стране.

Воспроизводимый вход после сборки Verify:

```sh
dotnet tools/CableRoutePlanner.Verify/bin/Release/net8.0/CableRoutePlanner.Verify.dll \
  --inspect-place-search <package-directory> <query-array.json> <report.json>
```

JSON-файл содержит массив строк. Отчёт сохраняет availability, реальные source ID/тип/название/контекст, попадание маркера в bounds, время и память без необходимости добавлять карту или APK в Git.

## Проверки требований

| Requirement | Evidence |
| --- | --- |
| Legacy, future/partial/corrupt index, query limits | `LegacyMapReportsMissingIndex`, `NewerIndexAndMissingRequiredBTreeReportUnsupported`, `PartialIndexAndCorruptDatabaseReportUnsupportedEvenForBlankQuery`, `EmptyOversizedAndCancelledQueriesDoNotEnumeratePlaces` |
| BY/RU, корпус/литера/дробь, дубли и отсутствующий номер | `SettlementVariantsAndDuplicateStreetContextsRemainSeparate`, `ExactHouseCorpusWinsOverSuffixSuggestionAndUnmappedNumberIsEmpty`, `ContextIntersectionPrecedesCandidateCap`, `ExactNameAliasBeatsMoreThanOneHundredContextOnlyMatches`, `test_python_address_package_is_searchable_with_shipped_reader`, `test_late_named_settlement_precedes_more_than_one_hundred_context_matches` |
| Точный дом до лимита | `ExactHouseNumberPrecedesMoreThanOneHundredNumericStreetTokenMatches`, `ExactHouseNumberWithExactContextPrecedesContextPrefixMatches`, `test_late_exact_house_number_precedes_numeric_street_token_matches`; XML → действующий генератор → shipped reader |
| Indexed plan и ограниченная опечатка | `PrefixIntersectionUsesBothBTreesWithoutTemporarySort`, `TypedHouseAndTypoProbesUseTokenEqualityAndIndexedContext`, `OneEditFallbackReturnsOnlyMappedStreetInMatchingContext`, `FallbackDoesNotCorrectTwoEditsShortTermsOrHouseNumbers` |
| Отмена и поздние ответы/ошибки | `RapidTypingDiscardsLateReplyEvenWhenProviderIgnoresCancellation`, `ClosingOrDisposingPreventsLateResultAndSelection`, `LateFailureAfterClosingDoesNotEscapeOrReplaceStatus`, `PlatformBackClosesSearchBeforeNavigatingAwayFromMap`, `EscapeClosesSearchAndCancelsItsPendingRequest` |
| GPS без принудительного разрешения | `FreshPermittedAndroidFixLabelsApproximateStraightLineAndAnchor`, `UnpermittedFixNeverDisplaysDistance`, `FutureOrStaleTimestampNeverDisplaysDistance`, `LastFreshBoundaryIsAllowed`, `DesktopNullDisabledAndStaleStatesHideDistance`, `ExistingFixUpdatesDistanceAndRevocationHidesItWithoutRequestingPermission` |
| Поворот камеры и охват на телефоне | `SearchSelectionFitsEveryProjectedCornerWhilePreservingRotation`: проверяет каждый экранный угол геометрии и маркер при 0°, 30°, 45°, 90°, 135°, 180°, 270° на 412×860, также 45° на Desktop; `SearchBeforeFirstLayoutKeepsLatestFocusOrRestoresOverviewWhenCleared` и `ClearingSearchBeforeFirstLayoutPreservesTheRestoredCamera` покрывают первую разметку/очистку |
| Финальный охват после offline limiter | `BoundarySearchFitsFinalLimitedViewportWithoutResettingRotation`: пакет [26,53,28,55], объект [26.001,54,26.0019,54.0527], 412×860, 45°; также противоположные границы/углы и первая разметка. Проверяются фактические экранные координаты всех вершин и маркера после limiter. `PackageSizedGeometryAndCornerMarkerFitTheFinalOverview` покрывает весь пакет и угловой маркер при обрезанном padding. Исходные 11 новых случаев воспроизведены красными на `970dd1c` перед исправлением |
| Невозможный фокус | `ImpossibleSearchFocusReportsFailureWithoutChangingCameraOrRoute`: геометрия/маркер вне покрытия и ложные metadata bounds; следующий корректный выбор работает. `ImpossibleFocusBeforeLayoutKeepsTheRestoredCameraAndReportsTheResult`, `UnavailableFocusUnderAnActiveCameraConstraintReportsFailure` проверяют отложенный фокус и явный отказ при действующем ограничении камеры, без ослабления offline limiter |
| Выбор сохраняет точки и фокусирует геометрию | `SearchSelectionHighlightsMappedGeometryFramesItAndPreservesRoutePoints` в Avalonia Headless на 412×860 и 1024×768; `InvalidIndexedGeometryShowsErrorWithoutChangingRouteOrThrowing` проверяет отказ и следующий успешный выбор; `test_distinguishes_localities_and_places_anchors_inside_areas`, `test_verified_building_entrance_and_duplicate_address_node` проверяют площади/вход |
| Python → C# → распакованный Android package | `test_python_address_package_is_searchable_with_shipped_reader`, `test_python_android_chunks_install_through_runtime_unpacker_and_reader` |

## Платформы и доставка

Linux cross-publish самодостаточного net6.0/win-x86 завершился успешно; целевая Windows 7 SP1 x86 не запускалась. Ожидаемый NETSDK1138 сообщает о завершённой поддержке net6. Все платформенные результаты ниже относятся только к явно выполненным проверкам. Физические Android, Windows 7 VM и Windows x64 не доступны здесь; авиарежим, физические multitouch-жесты, движение/повороты карты и экранная атрибуция на них **NOT VERIFIED**. Headless Avalonia и Linux cross-publish не заменяют эти строки.

Обычный PR APK содержит прежний неиндексированный минский пакет: успешный startup является только отрицательной проверкой legacy-совместимости. Положительные проверки поиска выполняют реальные сгенерированные индексированные фикстуры и Avalonia Headless; запуск на устройстве из обычного PR APK их не подтверждает. Полный exact-head индексированный APK и его метрики ожидают независимой перепроверки точного исправленного head и явного заказа родителя при свободной country-capacity. Дорожный run 47150079352 завершён; самостоятельный ручной запуск country workflow не выполняется.

Новый GUI-баннер/лицензионные уведомления не добавлены; существующая атрибуция и упакованные NOTICE/лицензии не изменены. Перед выпуском остаётся визуальная проверка существующей атрибуции на целевых устройствах. Публичное развёртывание и release не выполняются. Exact-head полный APK и оба ZIP получают существующим workflow **Full Belarus offline builds**, `mode=demo`; ссылка, SHA и фактический статус фиксируются в PR. При занятой concurrency group `full-belarus-installers` запуск ожидает согласования и не запускается конкурирующая пересборка.

## Референсы

OsmAnd использован только как UX/алгоритмический референс: адресная иерархия, фактические варианты номеров, порядок токенов и отмена старого запроса. Реализация C#/SQLite и подготовка исходного OSM собственные; код, бинарные индексы, ресурсы и данные OsmAnd не переносились.

- [Описание адресного поиска, pinned f7e8f52](https://github.com/osmandapp/web/blob/f7e8f52f8f1ed9a1c0b0018424eae3ee35abfb4f/main/docs/user/search/search-address.md).
- [SearchCoreFactory.java, pinned 5a8453f](https://github.com/osmandapp/OsmAnd/blob/5a8453fc458eae4d08bd180ce0c7d59a91ae9b6f/OsmAnd-java/src/main/java/net/osmand/search/core/SearchCoreFactory.java).
- [SearchUICore.java, pinned 5a8453f](https://github.com/osmandapp/OsmAnd/blob/5a8453fc458eae4d08bd180ce0c7d59a91ae9b6f/OsmAnd-java/src/main/java/net/osmand/search/SearchUICore.java).
