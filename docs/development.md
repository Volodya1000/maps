# Локальная проверка перед отправкой

Каждый desktop-запуск пишет тесты и coverage в новый подкаталог `artifacts/tests/<run-id>`. Gate и HTML используют только этот запуск: ошибка сборщика покрытия не может пройти за счёт старого успешного отчёта.

Нужны Git, Python 3.12, uv 0.13.9 и SDK из `global.json`. Для аудита автономности Linux нужен `strace`. Установите hooks один раз в каждом клоне:

```sh
uv sync --locked
uv run --locked pre-commit install
```

Pre-commit проверяет changelog-фрагмент, синтаксис Python/JSON/TOML/YAML, форматирование C#, Release-сборку с предупреждениями как ошибками, весь набор .NET-тестов, coverage gate и аудит автономности на Linux. C# анализируется встроенными [.NET SDK analyzers](https://learn.microsoft.com/dotnet/fundamentals/code-analysis/overview) уровня 8.0 `All`, а также `SonarAnalyzer.CSharp` и `Meziantou.Analyzer`. Избранные code-style диагностики повышены до warning и потому тоже блокируют Release-сборку. XML-документация для каждого публичного API не требуется.

Правила находятся в `Directory.Build.props` и `.editorconfig`. Исправляйте причину предупреждения в коде; не используйте `#pragma warning disable`, `#nullable disable`, `WarningsNotAsErrors`, `SuppressMessage` или массовое отключение правил. Единственное текущее исключение — точечный `AVLN3001` для DI-only Avalonia views: публичный конструктор для runtime loader нарушил бы фабричную архитектуру; причина зафиксирована рядом с настройкой проекта. Новые исключения допустимы только после такого же исследования и документирования.

CI вызывает тот же `tools/check.py`, а не копию его команд. Отсутствие инструмента завершает проверку ошибкой. Для первичной подготовки Playwright в Linux можно установить системные зависимости командой `npx --package playwright@1.55.1 playwright install-deps chromium`.

В Windows desktop CI SDK из `global.json` устанавливается в `${{ runner.temp }}/dotnet` через `DOTNET_INSTALL_DIR`. Изоляция от общесистемной установки runner применяется из-за повторявшегося сбоя обнаружения CLI в `dotnet format` ([dotnet/sdk#44957](https://github.com/dotnet/sdk/issues/44957)); команды форматирования, сборки, тестов и quality gates остаются теми же.

```sh
uv run --locked python tools/check.py lint
uv run --locked python tools/check.py desktop
uv run --locked python tools/check.py data
uv run --locked python tools/check.py terrain
uv run --locked python tools/check.py android
uv run --locked python tools/check.py all
uv run --locked pre-commit run --all-files
uv run --locked pre-commit run --all-files --hook-stage pre-push
```

`lint` дополнительно проверяет локальные AXAML includes, запускает штатный `dotnet sln list`, actionlint, расширенный Ruff и `ruff format --check`. Полная XML/project validation выполняется SDK restore/build в `desktop`; CSS проверяется Stylelint в существующем `terrain`-проходе. Надёжный кроссплатформенный форматтер AXAML с подтверждённой совместимостью Avalonia 11 не подключён: форматирование отдельно не проверяется, а компиляция Avalonia и локальные include-инварианты остаются проверками разметки. Для actionlint используется зафиксированный pre-commit hook `rhysd/actionlint` в manual-stage, который запускается ровно один раз из `tools/check.py lint`; требуется Go 1.23.4+ (официальный архив с go.dev/dl на рабочих станциях, `actions/setup-go` в CI).

`desktop` выполняет restore, единый `dotnet format` для whitespace/style/analyzers, Release build и единственный запуск xUnit-тестов с Coverlet. Покрытие собирается в Cobertura, проверяется `tools/check_coverage.py`, а HTML создаётся ReportGenerator в `artifacts/coverage-report`. Минимумы — 85% строк и 80% ветвей; проценты считаются по суммарному числу покрытых и всех строк/ветвей, а не как среднее проектов. В статистику входят Domain, Application, ViewModels, Infrastructure, Persistence и UI. Desktop/Android entry points и тестовая сборка не входят; Android анализируется отдельной Android-проверкой.

[Ресурсы и стили Avalonia](ui-styling.md) описывают палитру, подключение StyleInclude и раздельные обязанности разметки и оформления.

Windows publish записывает RID-зависимости в отдельный `obj/publish.win-x64.lock.json` каждого проекта. Обычные `packages.lock.json` сохраняются: повторный locked restore должен проходить после публикации. Структура тестовых каталогов описана в [README тестов](../tests/CableRoutePlanner.Tests/README.md).

Для просмотра отчёта локально откройте `artifacts/coverage-report/index.html`. Непокрытые строки и покрытие классов/методов видны в HTML. `line coverage` показывает выполненные исходные строки, `branch coverage` — выполненные варианты условных переходов. Сгенерированный компилятором/Avalonia/Fody код и сторонние библиотеки исключаются в `coverage.runsettings`; самостоятельно написанный прикладной код не исключается.

На Windows desktop-проверка также публикует самодостаточную win-x64 сборку, на Linux проверяет отсутствие внешних сетевых обращений Verify. Отдельный тест получает 30 секунд до диагностики зависания, весь запуск с Coverlet — общий лимит команды `run` в 600 секунд. Прежние 180 секунд обрывали ещё работающий набор на Windows: в [PR #80, run 48579037260](https://github.com/Volodya1000/maps/actions/runs/48579037260/job/149268188344) успели пройти 985 из 1482 тестов без ошибок. Console logger сохраняет имена и длительности завершённых тестов даже при тайм-ауте до записи TRX; CI дополнительно ограничивает длительность job 15 минутами. Вторая matrix-ОС, установка Windows-пакета и Android-эмулятор остаются платформенными проверками: Linux-hook не может доказать их прохождение. Эмулятор требует Android SDK/adb и аппаратной виртуализации, которой в некоторых средах разработки нет. В CI дорогая сборка APK начинается только после успешных quality/desktop jobs; новый коммит отменяет устаревший запуск.

Перед коммитом добавьте изменения в index: проверка фрагмента читает именно staged-содержимое. Один PR должен добавить собственный фрагмент; существующие фрагменты других PR не заменяют новый. Пример: `changes/5.refactor.md`. CI сравнивает с фактической базовой веткой PR, включая зависимые PR. [Правила и сборка релиза](../changes/README.md).

Для зависимого PR задайте `CHANGELOG_BASE=origin/<родительская-ветка>` перед запуском hooks, чтобы локальное сравнение использовало ту же базу, что и CI. Для обычных PR база по умолчанию — `origin/main`.

Не используйте `--no-verify` для обычной отправки. Не заявляйте успешную проверку Android/Windows только на основании сборки на другой ОС. Локальная проверка убирает воспроизводимые ошибки перед Actions, но не отменяет независимую проверку целевых платформ.

Полная карта в CI получается из версионированного Release; кеш служит ускорением. [Источники, SHA-256, обновление и восстановление геоданных](ci-geodata.md).

Для полной карты Android smoke использует `--full-map --wait-map-ready`.
Единый бюджет `FULL_MAP_SETTLE_SECONDS` в `tools/android_smoke.py` составляет
600 односекундных наблюдений на запуск плюс время команд adb; готовность карты
завершает ожидание сразу. Обычные пакеты используют прежний `--settle-seconds`.
В [PR #72, run 46142284268](https://github.com/Volodya1000/maps/actions/runs/46142284268/job/140975549899)
прежние 180 наблюдений закончились на штатном `PRAGMA integrity_check` после
распаковки 2464 МБ и SHA-256-проверки. Профиль полной карты применяется в PR,
demo и offline-packages; проверки SHA-256, SQLite, process-scoped map-ready,
resumed Activity, crash buffer и повторного запуска остаются обязательными.


## Контракты Python/C#

`lint` обязательно запускает locked mypy в строгом режиме для типизированной
границы: JSON `routingOptions`, классификация OSM и сгенерированные имена terrain.
Список модулей находится в `[tool.mypy]` корневого `pyproject.toml` и расширяется
поэтапно. Domain `TerrainKind` остаётся источником истины; Python Literal
генерируется из него (`uv run --locked python tools/generate_terrain_contract.py`),
а `--check` внутри lint выявляет переименования и устаревшую генерацию.

`data` требует SDK из `global.json`: контрактные тесты создают маленький пакет
реальным Python pipeline, читают его действующим C# reader и распаковывают
Python-created Android chunks тем же компонентом, который использует Android.
Проверяются SQLite v3, связи переходов и совместимость v1/v2. Это не заменяет
установку APK в эмуляторе и проверку физического устройства.

В необязательном индексе поиска v1 строка `own_name_tokens=1` в
`search_metadata` отмечает поддержку точных имён населённых пунктов и улиц.
Для каждого реального имени и варианта в `search_tokens` есть специальная
запись с префиксом U+001F и уникальными нормализованными токенами через пробел,
отсортированными в порядке UTF-16. Контекст населённого пункта и района
добавляется только как обычные токены. Поиск сначала выполняет точное сравнение
по ключу для специальных записей, затем ищет обычные токены и префиксы в
оставшемся лимите. Пакеты v1 без специальных записей используют обычный поиск.

`house_number_tokens=1` отмечает типизированные ключи домов: U+001E и один
нормализованный номер, взятый только из реального `house_number`. Число из
названия улицы таким ключом не становится. Equality-проба по этому ключу
сначала пересекает все обычные токены с точным контекстом, затем с префиксами;
оба этапа входят в общий лимит 100 кандидатов. Для нового приоритета точного
дома старый индекс v1 пересобирается генератором; без ключей он сохраняет
прежний обычный поиск.

Coverage gate выбирает Cobertura по вложению единственного TRX текущего
UUID-прогона; подтверждённая идентичная Windows-копия того же вложения допускается.
Независимые, отличающиеся или неоднозначные отчёты отклоняются; выбор по `mtime`
запрещён. Gate и ReportGenerator используют один подтверждённый отчёт.

[Измерения производительности CI и opt-in эксперименты](ci-performance.md) описывают критический путь, методику gzip/профилирования и метки для быстрой итерации.
