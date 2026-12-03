# Тип леса

«Сведения о лесе» включает просмотр исходного лесного полигона по нажатию на
карту. «Тип леса» показывает `Лиственный`, `Хвойный` или `Смешанный` только для
OSM `leaf_type=broadleaved`, `needleleaved` или `mixed` соответственно.
Отсутствующий, неподдерживаемый признак или старый пакет дают `нет данных`.
Тип относится к исходному объекту OSM; это не подтверждение полевой проверки.
Режим просмотра работает и при выключенном «Добавлять точки». После выключения
просмотра прежний режим добавления точек сохраняется.

Базовые форматы SQLite/XML v1 и страны v3 прежние. Новые пакеты объявляют
`forest_attributes_version=1`; таблица `forest_attributes(feature_id,leaf_type)`
содержит только известные значения 1/2/3. `feature_id` связан с `features.id`,
а `features.source_id` сохраняет исходный OSM way/relation. В C# это optional
`MapFeature.ForestAttributes` с `ForestLeafType` и `SourceId`. Чтение старых
v1/v2/v3 не требует таблицы. Заявленное расширение без таблицы или с другой
версией отклоняется; неизвестное числовое значение читается как `Unknown`.
`--finalize-only` не приписывает расширение старой базе без таблицы.

Просмотр запрашивает исходные геометрии и проверяет попадание в Polygon или
MultiPolygon с учётом внутренних колец. Растровая подложка и упрощённые LOD не
служат источником типа. При перекрытии выбирается наименьший подходящий
полигон, затем меньший ID; это выбор объекта, не слияние классификаций.
Отменённые или заменённые запросы не публикуют запоздалый результат.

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
- `ForestInformationTests.InspectionShowsReportedTypeWithoutAddingPointsAndNormalTapStillAdds`: общий интерфейс мышью и touch на ширине 390/1100, русский текст/unknown, оба режима добавления, сохранение обычных нажатий.
- `InspectionUsesSourceMultipolygonAndExcludesItsHoleAndOutside`: исходный MultiPolygon, отверстие, второй остров, внешняя область, отмена.
- `ForestMetadataRoutingTests.LeafTypeDoesNotChangeRouteGeometryMetricsOrCost`: равенство геометрии, метрик и стоимости для всех типов.

Синтетические снимки и ограничения платформенной проверки: [evidence](evidence/forest-type/README.md).
