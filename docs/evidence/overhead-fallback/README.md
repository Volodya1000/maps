# Воздушный переход для новой фотографии

## Пять последовательных точек, 9 декабря

На базе `84f6ffe0e49e305c0c578d9a13e8a2e7a5f367f8` воспроизведён
отказ для [пяти точек со скриншотов](five-waypoints.json).
`EnclosedRoadProposal.TryCreate` отклонял любой набор, кроме двух точек;
проверка сохраняемой геометрии `RoadAfterConventionalSearch` также требовала
две вершины. Общий запасной вариант теперь собирает дорожные контакты
последовательных участков и проверяет всю ломаную, сохраняя каждую исходную точку.
Старые свидетельства кольца и открытой дороги сохраняют прежние правила.

`ScreenshotFiveWaypointsBuildAnOverheadRouteOnBundledMinsk` и
`MultipleWaypointsRetainSeparateOverheadContactsAndSurviveReload`: исходная
реализация — 2 FAIL с `NoRouteInSearchArea`, исправленная — 2 PASS.
Полный профильный запуск — 112 PASS, 0 FAIL, 0 SKIP:

```sh
dotnet test tests/CableRoutePlanner.Tests --no-restore --filter \
  'FullyQualifiedName~OverheadFallbackTests|FullyQualifiedName~ConceptualCrossingTests|FullyQualifiedName~RouteElevationUiTests|FullyQualifiedName~MapViewModelRefactoringTests'
dotnet tools/CableRoutePlanner.Verify/bin/Release/net8.0/CableRoutePlanner.Verify.dll \
  samples/real-geodata-fixtures/minsk artifacts/five-waypoints.geojson \
  53.944718,27.502745 53.945378,27.502633 53.945518,27.503609 \
  53.946482,27.504787 53.946230,27.502199
```

На встроенном Minsk-пакете получено **443,20 м, 4 воздушных перехода**;
кабель с запасом 10% — **487,52 м**. Контакты: `way/426476904`,
`way/63073246`, `way/116861402`, ещё один отдельный контакт `way/63073246`.
Порядок всех пяти точек сохранён. Пересборка карты не требуется.

Положительные и отрицательные контроли: обычный мост при промежуточной точке,
независимая стена зданий/воды, общий лимит длины и JSON round trip.
Поддельный контакт на хорде между крайними точками не принимается за контакт
с фактической ломаной. Отмена и ресурсные ограничения прежнего обычного поиска
по-прежнему не разрешают запасной вариант.

Из отчёта и выбора маршрута убрано «2D»; горизонтальная основа расчёта
подписана словами. Счётчик называется «Воздушных переходов», строка
«Подтверждённых переходов» удалена. Четыре текстовых контрактных теста дали
4 FAIL до изменения форматтера и 4 PASS после него.

## Предыдущая фотография с двумя точками

Исходная версия: PR #80, `215052337ddaadb062c82016315a801829adfdcf`.
Пара `53.946396, 27.499958` → `53.946878, 27.500456` пересекает
`way/479303157` в закреплённом Minsk-пакете. Источник содержит только
`highway=service`; покрытие, полосы и направление неизвестны. Geometry —
MultiLineString. Приготовление карты и исходные теги не меняются.

`test_bundled_minsk_service_road_offers_air_crossing_for_new_screenshot`
запущен на исходной реализации: 1 выполнен, 1 FAIL, ожидался
`conceptual_only`, получен `no_route`. После исправления тот же тест: 1 PASS.

Воспроизведение через тот же SQLite reader и planner, которые использует приложение:

```sh
dotnet build tools/CableRoutePlanner.Verify -c Release -p:RestoreLockedMode=true
dotnet tools/CableRoutePlanner.Verify/bin/Release/net8.0/CableRoutePlanner.Verify.dll \
  --crossing samples/real-geodata-fixtures/minsk \
  docs/evidence/overhead-fallback/new-screenshot.json \
  artifacts/new-screenshot-result.json
```

Общий fallback проверен тестами `OverheadFallbackTests`: на прежней реализации
8 выполнено, 5 FAIL / 3 PASS, без пропусков. Пять отказов — четыре варианта
неизвестных/неподходящих дорожных данных и два пересечения на одном маршруте.
Положительные контроли обычного моста и независимых препятствий проходили.

Новый reason `RoadAfterConventionalSearch` сохраняет локальный контакт исходной
дороги. Он не утверждает, что дорога образует замкнутое кольцо. Отдельный проектный
статус сохраняется при записи/чтении; предложенные переходы не становятся
подтверждёнными. © OpenStreetMap contributors, ODbL 1.0.

Дополнительные regression пары RED → GREEN: три замечания ревью
(`ConventionalBridgeContactCanPrecedeAnOverheadContactOnAnotherRoad`,
`NearbySeparateContactsOfOneMultipartRoadAreBothRetained`,
`SavedOverheadContactMustCrossInsideBothSegments`) сначала дали 3 FAIL;
`GroundDetourExceedingLengthLimitStillAllowsShorterOverhead` — 1 FAIL;
`UnderpassPreferenceIsPreservedWhenAnotherRoadRequiresOverhead` и
`LaterSearchFailurePreservesAnEarlierLengthDiagnostic` — 2 FAIL / 1 PASS
(отключённый подземный переход уже корректно оставался воздушным).
Сохранённые события сопоставляются со свидетельствами взаимно однозначно,
а не только по общему количеству.
