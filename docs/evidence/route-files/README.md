# Проверка обмена маршрутами

## Windows

`windows-route.png`, `windows-export.png` и `windows-library.png` получены в окне
Avalonia утилитой `CableRoutePlanner.UiCapture` с тестовой картой Минска.
Она сначала строит маршрут и открывает экспорт, затем сохраняет один маршрут
в отдельной тестовой библиотеке. `windows-import-picker.png` показывает системный
диалог выбора JSON, открытый в Windows в первой версии панели.
Ручное сохранение через диалог Windows не проверено.

## Android

`tools/android_route_files_probe.py` проверяет отсутствие готовой библиотеки в APK,
импорт через системный выбор файла, расчёт, экспорт в `routes.json` и открытие
готового результата. Снимки и деревья доступности хранятся в
`android-startup-evidence/route-files` соответствующего запуска CI.

## Примеры

[Скачать файлы и проверить вручную](../../route-files.md).
`DownloadableExamplesOpenAndMatchTheBelarusCatalog` проверяет реальные файлы,
порядок точек и параметры всех 21 примера. Они копируются только в тестовые
данные. Новая установка остаётся пустой до явного импорта.
`ImportOpenAndExportWorkThroughCompiledBindings` проверяет сенсорное управление
при размерах окна 360×640 и 1280×850.
