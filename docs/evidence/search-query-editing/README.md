# Редактирование запроса после выбора места

Исправление для PR #79 подготовлено на основе `6665018`
(`codex/offline-place-search-20261203`). Эта же ветка получает обновление.

Нажатие на название выбранного места открывает поиск, переводит фокус в поле
и выделяет прежний запрос для замены. Координаты, высота и масштаб скрыты,
пока поиск открыт или место выделено. После закрытия поиска без выделения
плашка возвращается.

Кнопки «+» и «−» скрыты на Android независимо от ориентации, а также в узком
desktop-окне (менее 760 DIP). В широком desktop-окне кнопки остаются.
`SearchPanelKeepsZoomAvailableThroughPhoneGesturesOrDesktopButtons` проверяет
pinch при открытом и закрытом поиске, отсутствие случайно добавленных точек и
доступность кнопок на desktop. `OrdinaryZoomOutKeepsForestLabelWithoutASettingOrAddingWaypoints`
и `SameForestRemainsVisibleThroughTwoMoreOrdinaryZoomOutSteps` теперь используют
pinch на узком экране и сохраняют прежние проверки подписей леса.

Целевой запуск `PlaceSearchUiTests|MapInformationTests|ForestLabelZoomInteractionTests|ForestLabelWiderZoomTests|MapMultitouchTests`
после скрытия кнопок: **70 passed, 0 failed, 0 skipped**.

Проверка `PlaceSearchUiTests.TappingSelectedPlaceEditsQueryAndKeepsInformationHiddenUntilSelectionIsCleared`
проходит на размерах 320×640, 412×860, 800×420 и 1280×850. Она отправляет
сенсорные события в реальные элементы Avalonia, выбирает Минск, нажимает
название выбранного места, вводит Гомель, выбирает новый результат и проверяет
фокус, замену текста, сохранение точек маршрута и видимость плашки.
Фикстура поиска синтетическая; геометрия и алгоритм офлайн-поиска не менялись.

Команда узкой проверки:

```sh
dotnet test tests/CableRoutePlanner.Tests/CableRoutePlanner.Tests.csproj --no-restore -c Release --filter FullyQualifiedName~TappingSelectedPlaceEditsQuery
```

Результат: 4 passed, 0 failed, 0 skipped.

Полные локальные проверки на Linux с .NET SDK 8.0.427:

| Команда | Результат |
| --- | --- |
| `uv run --locked python tools/check.py lint` | **PASS**: AXAML includes, архитектура, Ruff, mypy, actionlint, YAML и 137 tooling-тестов |
| `uv run --locked python tools/check.py desktop` | **PASS**: locked restore, форматирование, Release build (0 warnings, 0 errors), 1250 passed |
| Coverage gate | **PASS**: строки 95.5% при минимуме 85%, ветви 89.0% при минимуме 80% |
| Аудит автономности Linux | **PASS**: внешних сетевых обращений нет |

Идентификатор полного тестового прогона: `4a5d9e99e03a40fe9b21facb5082f0d2`.

Официальный Avalonia Docs MCP недоступен в инструментах этой сессии.
Для обновления PR установлены Android SDK API 34, build-tools 34.0.0,
.NET Android workload и JDK 17; сборка APK проверяется обязательным pre-push
hook. Проверка клавиатуры/жестов на устройстве или эмуляторе — **NOT VERIFIED**.
Headless-проверка не подтверждает поведение системной клавиатуры Android.
