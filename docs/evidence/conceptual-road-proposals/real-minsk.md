# Реальные воздушные переходы: Минск, PR #80

Это реальные координаты и геометрии из закреплённого OSM-снимка Минска,
а не синтетическое кольцо. Все три пары пересекают одну лесную дорогу
[`way/484756601`](https://www.openstreetmap.org/way/484756601).
Источником служит `samples/real-geodata-fixtures/minsk/source.osm.gz` с SHA-256
`a6c023fe71f4516695e221679a45ecd6d1bec1f84c13d8e9adc68d09613e82d1`.
Это снимок репозитория, не запрос текущего состояния OSM. © OpenStreetMap
contributors, ODbL 1.0; лицензии сохранены в каталоге пакета.

## Почему исходная пара не работала

На HEAD `51e151d0d78b9a2074a40c76128863555e900d9b` фактический Verify `--crossing`
вернул `no_route`: [полный JSON](real-minsk-before-result.json),
[живой снимок прежнего отказа](real-minsk-before.jpg).
Дорога имеет `highway=track`, `surface=gravel`, `width=3` в исходном OSM.
Направление и полосы не заданы. Контакт исходной пары —
`53.95609979425339, 27.485070789621677`, угол 89,28°.

Гравий не относится к разрешённым обычным dirt/sand-пересечениям. Прежний
проектный алгоритм требовал единственный замкнутый асфальтовый way и явно
подтверждённые теги 1+1, включая `lanes:both_ways=0`. Реальная дорога открыта,
гравийная и без полос: она не могла попасть в этот срез. Это не ошибка шага
сетки. Кроме того, прежний встроенный SQLite не содержал дорожных атрибутов.

## Проверенные пары

Ввод — **широта, долгота**. В новом приложении откройте встроенную карту Минска,
очистите точки, добавьте выбранную пару через «Ввести координаты» и нажмите
«Построить маршруты». Дополнительных переключателей не требуется. Используйте
новую сборку PR с обновлённым пакетом: прежний APK и старые внешние SQLite сами
не приобретают дорожные атрибуты.

| № | Точка 1 | Точка 2 | Длина 2D | Результат |
| --- | --- | --- | --- | --- |
| 1, исходная фотография | `53.955890, 27.485706` | `53.956214, 27.484725` | 73,60 м | 1 проектный воздушный переход |
| 2, южнее | `53.955850, 27.485400` | `53.955820, 27.484700` | 45,92 м | 1 проектный воздушный переход |
| 3, севернее | `53.956020, 27.485480` | `53.956270, 27.484750` | 55,26 м | 1 проектный воздушный переход |

У всех результатов `status=conceptual_only`, `ordinaryAlternativeCount=0`,
`conceptualAlternativeCount=1`, `ProposedOverheadCrossings=1`, подтверждённых
переходов 0. Причина `LocalRoadAfterConventionalSearch` означает неудачу обычных
попыток в доступной области; она не утверждает, что эта открытая дорога замыкает
территорию или что переходов нет нигде за пределами поиска. Неизвестные полосы
сохранены как null, направление — Unknown.

Название «Воздушный переход (две мачты по 9 м)» — подпись проектного варианта
модели. Геоданные и эти снимки не подтверждают проектирование и размещение мачт.

## Живые скриншоты

JPEG получены из обычного Linux Desktop entrypoint, Skia/Mapsui, на встроенном
пакете Минска. Координаты введены вручную через UI. Это не Android-скриншоты.
Растры не дорисованы и не заменены схемами; шрифт только для процесса направлен
на установленный DejaVu Sans через временный Fontconfig. UI использовал обычные
настройки с начальным шагом 25 м; Verify отдельно проверил шаг 10 м с фотографии.

### Исходная пара

![Пара 1: реальная карта и проектный воздушный переход](real-minsk-1-map.jpg)

![Пара 1: точные координаты и полученный маршрут](real-minsk-1-points.jpg)

### Пара 2

![Пара 2: реальная карта и воздушный переход](real-minsk-2-map.jpg)

[Снимок введённых координат](real-minsk-2-points.jpg).

### Пара 3

![Пара 3: реальная карта и воздушный переход](real-minsk-3-map.jpg)

[Снимок введённых координат](real-minsk-3-points.jpg).
[Снимок счётчиков: 1 предложенный / 0 подтверждённых](real-minsk-counts.jpg).

## Воспроизведение и регрессии

Сценарии: [1](real-minsk-1.json), [2](real-minsk-2.json), [3](real-minsk-3.json).
Полные результаты с диагностикой обычных попыток:
[1](real-minsk-1-result.json), [2](real-minsk-2-result.json), [3](real-minsk-3-result.json).
Время и peakWorkingSet в этих файлах относятся к отдельным запускам; это не
сравнение производительности и не измерение Android.

```sh
dotnet build tools/CableRoutePlanner.Verify -c Release
dotnet tools/CableRoutePlanner.Verify/bin/Release/net8.0/CableRoutePlanner.Verify.dll \
  --crossing samples/real-geodata-fixtures/minsk \
  docs/evidence/conceptual-road-proposals/real-minsk-1.json artifacts/minsk-air.json
```

| Requirement | Evidence |
| --- | --- |
| Исходная пара и две соседние на реальном importer → reader → planner | `test_real_minsk_gravel_track_offers_air_crossing_for_screenshot_coordinates`: 3 subcases RED (`no_route`) на 51e151d → GREEN (`conceptual_only`) |
| Встроенный пакет работает без ручной пересборки карты пользователем | `test_bundled_minsk_offers_air_crossing_without_a_manual_map_rebuild` |
| Не выдумывать полосы, сохранять статус при JSON round trip | `OpenGravelTrackOffersLocalProposalWithoutInventingLanesAndSurvivesReload`: RED → GREEN |
| Обычный мост выигрывает; вода, вторая дорога и непоперечный контакт запрещены | `OpenTrackWithConventionalBridgeKeepsOrdinaryRoute`, `LocalProposalPreservesIndependentRestrictions` |
| Открытый way не становится доказанным кольцом | `OpenRoadAfterFailedSearchCannotClaimClosedBoundaryProof` |
| Противоречивые дорожные атрибуты и испорченная геометрия не принимаются | `LocalRoadEvidenceCannotReplaceContradictionsWithUnknowns`, `SavedLocalContactCannotAcceptGeometryRejectedByFreshPlanning`: отдельные RED → GREEN |

Проверки и точный итоговый commit указаны в PR. Полная Беларусь, GUI Windows и
физический Android в этой проверке не исследовались; новые реальные пары
доказывают только эти три локальных сценария на закреплённой карте Минска.
