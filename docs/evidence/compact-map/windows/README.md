# Windows: до и после

Реальное окно Avalonia на GitHub Actions Windows Server 2022, клиентская область.
Данные — встроенный район Минска. ОС, ревизия и SHA-256 UI-сборки:
[до](before/environment.json) · [после](after/environment.json).
Это не проверка Windows 7/10. Узкие окна показывают адаптивную вёрстку, а не Android-устройство.

| Страница / состояние | До | После |
| --- | --- | --- |
| Карта | [PNG](before/desktop-map.png) | [PNG](after/desktop-map.png) |
| Поворот карты | [PNG](before/desktop-map-rotated.png) | [PNG](after/desktop-map-rotated.png) |
| Поиск | [PNG](before/desktop-search.png) | [PNG](after/desktop-search.png) |
| Ручной ввод координат | [PNG](before/desktop-manual-coordinates.png) | [PNG](after/desktop-manual-coordinates.png) |
| Точки | [PNG](before/desktop-points.png) | [PNG](after/desktop-points.png) |
| Маршрут и профиль высот | [PNG](before/desktop-route.png) | [PNG](after/desktop-route.png) |
| Сохранение | [PNG](before/desktop-save-route.png) | [PNG](after/desktop-save-route.png) |
| Сохранённые маршруты | [PNG](before/desktop-saved.png) | [PNG](after/desktop-saved.png) |
| Переименование | [PNG](before/desktop-rename.png) | [PNG](after/desktop-rename.png) |
| Настройки | [PNG](before/desktop-settings.png) | [PNG](after/desktop-settings.png) |
| Настройки: прокрутка вниз | [PNG](before/desktop-settings-bottom.png) | [PNG](after/desktop-settings-bottom.png) |
| Узкое окно 320 | [PNG](before/narrow-320.png) | [PNG](after/narrow-320.png) |
| Узкое окно 360 | [PNG](before/narrow-360.png) | [PNG](after/narrow-360.png) |
| Узкое окно 393 | [PNG](before/narrow-393.png) | [PNG](after/narrow-393.png) |
| Узкое окно 420 | [PNG](before/narrow-420.png) | [PNG](after/narrow-420.png) |
| Горизонтальное окно 800×420 | [PNG](before/landscape-800.png) | [PNG](after/landscape-800.png) |

Варианты: [одна строка «Точки касанием»](after/variant-393-single-line.png), [подпись «Поиск»](after/variant-420-search-label.png).

GPS-кнопка на Windows отсутствует в обеих версиях. Состояния Android GPS проверены отдельно UI-тестами.
