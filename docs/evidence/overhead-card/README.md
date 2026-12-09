# Плашка воздушного перехода

Текущие результаты на обеих парах координат с телефона, пять переходов и замеры A* собраны в [отчёте о маршрутизации](phone-routing.md).

## Предыдущая итерация

Изменение UI на базе PR #80, `84f6ffe0e49e305c0c578d9a13e8a2e7a5f367f8`.
Перед отправкой в PR изменения перенесены поверх
`cb9944c91c13e89c61dcc8171f995caf265bd497`, включая его обновлённые проверки
статистики и поддержку промежуточных точек. Приведённые ниже численные результаты
и RED/GREEN относятся к исходной базе `84f6ffe`; перед отправкой повторяются
штатные pre-commit и pre-push проверки на объединённой версии.
Маршрутизация, координаты, метрики, сохранение маршрутов, легенда и остальные
элементы интерфейса не менялись. Исходный `conceptual-overhead.svg` с двумя
кружками и стиль линии маршрута сохранены.

[Без поворота](overhead-card-0.png) · [Поворот на 90°](overhead-card-90.png).
Это изображения общего Mapsui-рендерера на Linux с синтетическими входами,
сохранённые тестом, а не снимки Android или Windows.

Плашка — один записанный `SKPicture`, общий для всех переходов. Фон, граница,
пиктограмма и текст рисуются средствами Skia, уже используемыми Mapsui.
Исходное растровое изображение не используется. Контуры и шрифты подготавливаются
один раз; на кадре не создаются SVG, шрифты или отдельные растровые плашки.
Заголовок 14 px / medium (с синтетическим утолщением при отсутствии medium
в системном шрифте), пояснение 12 px. Размер — 246 × 60 экранных единиц,
верхний край — на 34 единицы ниже центра перехода. Отступ защищает кружки
при любом угле поворота.

Прежний диапазон видимости `double.MaxValue` сохранён. Плашки участвуют
в существующей проверке столкновений подписей. При недостаточном расстоянии
до другого перехода они также скрываются, чтобы не закрывать чужие мачты;
при приближении восстанавливаются. Общий ключ, оставлявший подпись только
у одного перехода, больше не используется.

## Проверяемые контракты

| Requirement | Evidence |
| --- | --- |
| Единая плашка, пиктограмма и две строки текста | `CrossingCardStaysHorizontalBelowMastsDuringZoomRotationAndPan`: проверяются реальные пиксели заголовка, пояснения, фиолетовой пиктограммы и серой дороги, а также размер компонента |
| Горизонтальное положение, экранный размер, привязка к центру и отсутствие перекрытия мачт | Тот же тест: 0°, 45°, 90°, 180°, 270°, 317°; масштабы 0,25 / 1 / 5 / 20; сравнение изображений и координат после перемещения; для дробных координат допустим один пиксель сглаживания |
| Несколько переходов, столкновения и восстановление после приближения | `MultipleCrossingCardsRecoverAfterZoomAndClearWithSelectedRoute`: две плашки у своих центров; на дальнем масштабе плашки скрыты, оба знака мачт остаются; после приближения обе плашки возвращаются; снятие выбора очищает их |
| Интеграция с общим экраном без изменения остальных надписей | `SelectedSyntheticProposalShowsDistinctMarkerLegendAndSeparateStatistics`: размеры 412 × 860 и 1100 × 780, прежние легенда, статус и статистика, новая плашка вместо старой подписи |

Официальный Avalonia Docs MCP в окружении отсутствовал. AXAML, bindings,
зависимости и настройки платформ не изменены.

## Результаты локальных проверок

| Команда / результат | Статус |
| --- | --- |
| `uv run --locked python tools/check.py lint` | PASS, включая 136 tooling-тестов |
| `uv run --locked python tools/check.py desktop` | PASS: Release/analyzers/format, 1170/1170 тестов, 0 skipped; coverage 95,1% line / 88,3% branch; аудит автономности PASS |
| `uv run --locked python tools/check.py android` | PASS: подписанный Release APK, разрешения, встроенная карта и version metadata |
| self-contained `net8.0 / win-x64` publish | PASS; PE machine `0x8664` |
| self-contained `Win7Port=true / net6.0 / win-x86` publish | PASS; PE machine `0x14c` |
| staged changelog относительно базы PR `305aa35b4bf0d81eb98c5dab02e65ad8f47c28a4` | PASS |

TRX и Cobertura итогового desktop-прогона:
`artifacts/tests/ca3a8cb60cca465ab1af59c4bf955786`.
UI line coverage — 95,2%; общий branch coverage — 88,3%.

### Test-value evidence

Контрфактическая проверка заменяет только `MapAnnotationLayer.cs` точными байтами
из базы PR; тесты и остальные исходники остаются итоговыми. После проверки
исправленный файл восстанавливается в `finally`, выполняется повторная сборка.

| Contract / test case | Counterfactual | Without behavior | Correct implementation | Evidence / gap |
| --- | --- | --- | --- | --- |
| Плашка и её камера / `CrossingCardStaysHorizontalBelowMastsDuringZoomRotationAndPan` (6 случаев); несколько плашек / `MultipleCrossingCardsRecoverAfterZoomAndClearWithSelectedRoute` | Старый `MapAnnotationLayer.cs` из `84f6ffe`; SHA-256 `06dd85c169ac8fbc1ffebdaa7a436b7c715a78f1a72bfb918eabdf0ade41acb5` | Executed: detected — 7/7 FAIL, exit 1: плашек 0 вместо 1 или 2 | Executed: 7/7 PASS, exit 0; исправленный файл SHA-256 `88f8e4e089d4fab7aa3556acfb4a787ef6d29e0cf901e1af0b7b252ba734a0be` | `artifacts/tests/card-red-final`, `artifacts/tests/card-green-final`; оба TRX разобраны XML-парсером, пропусков нет |

Команда пары: `dotnet test tests/CableRoutePlanner.Tests --no-restore -c Release
--filter 'FullyQualifiedName~CrossingCardStaysHorizontalBelowMastsDuringZoomRotationAndPan|FullyQualifiedName~MultipleCrossingCardsRecoverAfterZoomAndClearWithSelectedRoute'
--logger trx --results-directory artifacts/tests/card-{red,green}-final`.
Итоговый production-файл `ConceptualCrossingCardSymbol.cs`: SHA-256
`477413e280e4bc4d8110c7d6c7dbc602b4b0aa6c30d8e332cc57ca80845a7292`.

## Производительность

Отдельное измерение CPU-отрисовки одной аннотации в Linux / .NET 8.0.427 /
Mapsui 4.1.9: 100 кадров прогрева, затем семь чередующихся серий по 500 кадров
с перемещением, поворотом и изменением масштаба, общий размер кадра 640 × 480.
Медиана старой подписи — 0,0722 мс/кадр, новой векторной плашки —
0,1239 мс/кадр; прибавка около 0,0517 мс. Измерение включает очистку кадра
и отрисовку одной аннотации, исключает PNG-кодирование, маршрутизацию и
остальные слои карты. Это не измерение FPS на Android или Windows 7.
Исходник измерения и сырые серии сохранены в
`artifacts/overhead-card/benchmark.cs` и `benchmark.json`; загруженная UI DLL
имеет SHA-256 `6b0f6ead998d047b91a5d02a5ba3644862cd2ada3249924f2bd32bdaf6699963`.

## Проверка целевых платформ

Windows и Android собираются в изолированных копиях той же базы с наложением
изменённых файлов; SHA-256 исходников сверяется с основной рабочей копией.
Команды совпадают с `tools/check.py android`, документированной публикацией
Windows x64 и параметрами `tools/Windows7Compatibility/build-win7-x86.ps1`.

Графический запуск Android, Windows и Windows 7 x86 — **NOT VERIFIED**:
исполнитель Linux, Windows VM и подключённого Android-устройства нет,
`/dev/kvm` отсутствует. Headless-проверки общей отрисовки и успешная сборка
пакетов не подтверждают жесты, GPU и производительность целевых устройств.

На устройствах остаётся проверить реальный маршрут с одним и несколькими
переходами: перемещение, pinch/wheel zoom, поворот на 90° и произвольный угол,
приближение после скрытия соседних плашек, переключение маршрута и повторное
открытие сохранённого маршрута. Оба кружка должны оставаться видимыми,
плашка — горизонтальной, текст — без пропусков и следов предыдущих кадров.

Preflight: diff ограничен двумя UI-классами, одним классом тестов, собственным
changelog-фрагментом и свидетельствами. Архитектура и локальные gates — PASS.
PR status: **BLOCKED для полной платформенной приёмки** — графический запуск
на запрошенных Android / Windows / Windows 7 x86 остаётся NOT VERIFIED.
