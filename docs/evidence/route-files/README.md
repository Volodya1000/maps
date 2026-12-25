# Проверка обмена маршрутами

## Windows

`windows-route.png`, `windows-export.png` и `windows-library.png` получены в окне
Avalonia утилитой `CableRoutePlanner.UiCapture` с тестовой картой Минска.
Она сначала строит маршрут и открывает экспорт, затем сохраняет один маршрут
в отдельной тестовой библиотеке. `windows-import-picker.png` показывает системный
диалог выбора JSON, открытый в Windows в первой версии панели.
Ручное сохранение через диалог Windows не проверено.

[Список из 21 маршрута](windows-import.png) и [выбор для экспорта](windows-selection.png)
сняты в том же окне с помощью локального варианта UiCapture. Вместо диалога
выбора тестовый адаптер передаёт `examples/routes/belarus.routes.json` штатному
JSON-кодеку. Заголовок списка содержит имя файла и число маршрутов.

## Android

[Проверка на Android 14](https://github.com/Volodya1000/maps/actions/runs/51835909889)
прошла на версии `2a58631`. На снимках видны [пустая библиотека](android-empty-library.png),
[выбор JSON](android-import-picker.png), [имя файла и задание](android-imported-collection.png),
[варианты экспорта](android-export.png), [системное сохранение](android-export-picker.png),
[повторный импорт](android-result-roundtrip.png) и [готовый путь](android-opened-result.png).

`tools/android_route_files_probe.py` проверяет пустую библиотеку, выбор файла,
отображение его имени, построение, экспорт маршрута «Минск Дрозды»
в `Минск_Дрозды.json` и открытие результата. Снимки и деревья доступности
сохраняются в `android-startup-evidence/route-files`.

## Примеры

[Скачать файлы и проверить вручную](../../route-files.md).
`DownloadableExamplesOpenAndMatchTheBelarusCatalog` проверяет реальные файлы,
порядок точек и параметры всех 21 примера. Они копируются только в тестовые
данные. Новая установка остаётся пустой до явного импорта.
`ImportOpenAndExportWorkThroughCompiledBindings` проверяет сенсорное управление
при размерах окна 360×640 и 1280×850.
