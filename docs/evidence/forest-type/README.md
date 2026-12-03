# Синтетический просмотр типа леса

`phone-mixed-linux.png` и `phone-unknown-linux.png` показывают действующий
Avalonia MapView на Linux, Skia headless renderer, 390×850; для
headless-снимка задан установленный DejaVu Sans. Шрифт продукта не менялся. Данные — созданный
для снимка квадрат, без реального места, названия, обследования или маршрута.
Переключатель и нажатие на карту выполнены через реальные Avalonia mouse events.

Это Android-oriented размеры интерфейса, не снимки Android/эмулятора/телефона.
Touch вход проверяется отдельными Avalonia headless-тестами; целевые Windows
GUI и физический Android этими снимками не подтверждаются.

[Контракт, тесты и изменение размера небольшой фикстуры](../../forest-types.md).

Локальные проверки: lint — 137 tooling; desktop — 1 039 .NET, 95.2% line /
88.4% branch; data — 295; Android Release APK содержит точные новые SQLite
и manifest и не запрашивает INTERNET. Файл SQLite имеет SHA-256
`13cb1783dd7a26fcae03949c0b0fd39eb0b5ac615970e7e522315166b200f916`.

Дополнительный all-files hook затронул неизменённый terrain spike: загрузка
его Chromium с CDN получила HTTP 403 `Domain forbidden`; эта проверка локально
NOT VERIFIED. В одном повторном desktop-прогоне существующий
`MapPreviewTests.RotatedRegionalMosaicKeepsCentreDetailedAndReusesABoundedSetOfImages`
получил 11 полигонов вместо 6; три отдельные проверки без изменений кода прошли.
Результат окончательных обязательных hooks и hosted CI приводится в PR.
