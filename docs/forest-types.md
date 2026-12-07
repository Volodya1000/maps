# Тип леса

Известный OSM `leaf_type=broadleaved`, `needleleaved` или `mixed` даёт
подпись прямо на лесе: «Лиственный лес», «Хвойный лес» или «Смешанный лес».
Информация включена по умолчанию; отдельного переключателя и карточки нет.
Отсутствующий/неподдерживаемый признак, старый пакет или отсутствие покрытия
оставляют лес без подписи. Тип относится к исходному объекту OSM; это не
подтверждение полевой проверки. Обычные режимы добавления точек прежние.

Базовые форматы SQLite/XML v1 и страны v3 прежние. Новые пакеты объявляют
`forest_attributes_version=1`; таблица `forest_attributes(feature_id,leaf_type)`
содержит только известные значения 1/2/3. `feature_id` связан с `features.id`,
а `features.source_id` сохраняет исходный OSM way/relation. В C# это optional
`MapFeature.ForestAttributes` с `ForestLeafType` и `SourceId`. Чтение старых
v1/v2/v3 не требует таблицы. Заявленное расширение без таблицы или с другой
версией отклоняется; неизвестное числовое значение читается как `Unknown`.
`--finalize-only` не приписывает расширение старой базе без таблицы.

Подписи используют существующий общий векторный слой аннотаций, отдельно от
растровой подложки. На принятом подробном масштабе (до 5 проекционных метров
на пиксель) `QueryMapAsync` читает исходные геометрии и типы; упрощённый LOD
начинается только выше 10 и не служит источником типа.

Для размещения исходный Polygon/MultiPolygon пересекается с границами пакета
и маской покрытия. Наибольшая покрытая часть получает одну внутреннюю опорную
точку с сохранением дыр. Для неё проверяются восемь близких альтернатив —
не дальше исходного расстояния до границы. Выбирается точка с большим
запасом, только если на ней помещается и прежний допустимый footprint.
Смещение локальное, а возможный прирост запаса ограничен двукратным;
шрифт, общий масштабный порог и подавление пересечений прежние. Это помогает
узким частям полигона показывать тип немного раньше при отдалении. `DataPackageInfo.Contains` дополнительно проверяет
точку. Подпись скрывается, если описывающий её круг с отступом не помещается
до ближайшей проекционной границы; исходная геометрия в EPSG:4326 также
должна покрывать обратную проекцию прямоугольника, содержащего весь круг.
Так наклонные рёбра маски не подменяются прямыми отрезками Mercator, и весь
текст остаётся на своём лесе при любом повороте.
Мелкие или узкие участки могут оставаться без подписи до приближения.
Якорь не зависит от viewport; повторные ответы одного объекта подавляются.
Общий слой разрешает пересечения, отдавая прежним подписям приоритет перед
типом леса. На обзорных масштабах тип скрыт. Смена пакета проверяется после
асинхронного запроса и при отрисовке, включая уже готовые/кэшированные ответы.

`forest_attributes.py` включён в recipe страны вместе с обоими импортёрами.
Существующий тест изменяет каждый cache input и проверяет смену ключа; новый
тест проверяет полноту списка по локальным импортам. В параллельном #78
добавляется отдельный `road_attributes.py`: при последующем объединении должны
остаться оба input. Ветка леса основана на main и не содержит код #78–80.

Плотность стволов, расстояние между деревьями и сомкнутость крон в этом
расширении отсутствуют. Они не вычисляются из типа леса, геометрии полигона
или canopy coverage. Правила проходимости и стоимости маршрутов прежние.
Новых GUI-уведомлений об источниках/лицензиях нет; прежние attribution,
NOTICE и лицензии сохранены.

## Маленькая существующая фикстура

Пересборка использует прежний `source.osm.gz` SHA-256
`a6c023fe71f4516695e221679a45ecd6d1bec1f84c13d8e9adc68d09613e82d1`.
Все 2 120 прежних строк `features`, включая WKB и исходные идентификаторы,
совпадают побайтно. Из 98 Forest известен тип у 31: 18 broadleaved,
1 needleleaved, 12 mixed; у 67 нет данных. Покрытие не экстраполируется на страну.
Пересобранные небольшие SQLite/manifest включены в эту ветку, чтобы стандартный
пример приложения мог читать имеющийся тип. Остальные файлы фикстуры прежние.

| Измерение | main, тот же Python/SQLite | С типом леса | Разница |
| --- | ---: | ---: | ---: |
| SQLite, байт | 684 032 | 688 128 | +4 096 |
| gzip level 9, mtime=0, байт | 355 519 | 357 657 | +2 138 |

Полная страна не пересобиралась и её размер не оценивался.

## Проверки

- `ForestAttributePackages.test_both_importers_preserve_only_recognized_polygon_and_multipolygon_types`: оба реальных импортёра, Polygon/MultiPolygon, внутреннее кольцо, точные типы и исходные way/relation, missing/unsupported.
- `test_finalize_only_preserves_known_capability_and_legacy_unknown`: завершение нового/старого пакета.
- `CrossLanguageContracts.test_forest_types_reach_reader_with_source_identity_and_legacy_unknowns`: Python → SQLite → действующий C# reader, v1/v2/v3 legacy.
- `test_declared_forest_capability_rejects_missing_table_and_unsupported_version`: повреждённое/неподдерживаемое расширение.
- `ForestInformationTests.LabelsAreVisibleByDefaultWithoutToggleAndOrdinaryMouseOrTouchStillAdds`: активированный MapView, мышь/touch, 390/1100, известный/неизвестный тип, оба режима добавления, отсутствие старой карточки/галочки.
- `ForestLabelTests.SourceTypesProduceOnlyRecognizedRussianLabels`: три точные русские подписи, missing/unknown/unsupported, повторный источник.
- `MultipolygonLabelAndEveryRenderedPixelStayInLargestIslandOutsideHole`: MultiPolygon, дырка, меньший остров; реальные пиксели текста на четырёх поворотах остаются на своём участке.
- `DiagonalCoverageUsesAuthoritativeGeographicEdgesForEveryGlyphPixel`: наклонная граница покрытия, четыре поворота, каждый видимый пиксель внутри исходной геометрии и `DataPackageInfo.Contains`.
- `ZoomRestoresFittingLabelsAndPanDoesNotDuplicateOrMoveTheirAnchors`: fit, масштаб 5/5.01, повторные источники, восстановление и стабильный якорь.
- `ForestMetadataRoutingTests.LeafTypeDoesNotChangeRouteGeometryMetricsOrCost`: равенство геометрии, метрик и стоимости для всех типов.

Синтетические снимки и ограничения платформенной проверки: [evidence](evidence/forest-type/README.md).

## Регрессия границы покрытия (#81)

`ForestCoverageTests.SqliteLabelsStayInsideSourcePolygonPackageBoundsAndCoverageMask`
читает настоящий синтетический SQLite: исходный лес пересекает границы пакета
и вогнутую маску, но видимая подпись остаётся внутри покрытия; рендеринг
не показывает текст в замаскированной/внешней области.
`LegacySqlitePackagesKeepTheForestUnlabelled` проверяет реальные v1/v2/v3 без
расширения. `InFlightLabelsAreDiscardedAfterPackageSwitch` задерживает чтение
и меняет пакет. `AlreadyFetchedLabelsCannotPublishAfterPackageSwitchAndReplacementIsClipped`
меняет пакет между получением и публикацией, проверяет старый кэш, затем новый
обрезанный якорь и повторную смену. Старый механизм inspection удалён, поэтому
его регрессии перенесены на действующий путь подписей.

## Умеренное отдаление после Android feedback

На контрольной геометрии подпись сохраняется после одного штатного нажатия
«−» и скрывается после следующего. Точный масштаб присланных Android-снимков
не установлен; сравнение выполняется в контролируемом viewport.
`ForestLabelZoomTests.TaperedForestKeepsItsLabelOneZoomStepOutButNotTwo`
проверяет три типа на 0.3/0.6/1.2;
`EarlierLabelRemainsNearbyStableAndEveryRenderedPixelStaysInsideForest` —
смещение, pan и пиксели на четырёх поворотах.
`ForestLabelZoomInteractionTests.OrdinaryZoomOutKeepsForestLabelWithoutASettingOrAddingWaypoints`
нажимает настоящую кнопку мышью и touch в активном MapView 1100/390.
`ExistingSmallPackageShowsKnownTypeAtModerateZoomAndKeepsUnknownSilent`
проверяет прежнюю маленькую SQLite на двух соседних уровнях масштаба.
Границы, дыры, legacy и смена пакета проверяются прежними регрессиями.
