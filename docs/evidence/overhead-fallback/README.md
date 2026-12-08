# Воздушный переход для новой фотографии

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
