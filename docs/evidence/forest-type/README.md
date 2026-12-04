# Синтетические подписи леса

[Телефонный размер](phone-labels-linux.png) — действующий Avalonia MapView,
390×850, Linux + Skia headless. [Desktop-размер](desktop-labels-linux.png) —
тот же экран 1100×850. Открыт экран с его исходным fit: галочка, нажатие для
просмотра и дополнительное приближение не нужны. Для headless-снимков выбран
установленный DejaVu Sans; шрифт продукта не менялся.

Оба снимка используют настоящий SQLite из `forest_label_demo.py`. Это четыре
вымышленных квадрата, без реального места, обследования или маршрута.
Слева сверху лиственный, справа сверху хвойный, слева снизу смешанный;
справа снизу неизвестный тип — зелёный участок без текста. Метаданные демо
явно называют его synthetic; attribution/NOTICE/лицензии стандартной карты
и приложения не изменены.

Это размеры Android-интерфейса, а не снимки Android/эмулятора/телефона.
Мышь/touch проверяются Avalonia headless-тестами. Windows проверяется отдельно
hosted desktop CI и сборкой Win7 x86; живой Windows GUI и физический Android
этими снимками не подтверждаются.

## Маленький Android demo APK

Генерация только четырёх участков, без скачивания карты:

```sh
uv run --locked --project tools/GeodataPreparation python tools/GeodataPreparation/forest_label_demo.py --output artifacts/forest-label-demo
```

Сборка использует тот же Android entry point с
`-p:GeodataDirectory=<абсолютный artifacts/forest-label-demo>` и отдельным
`-p:ApplicationId=by.cablerouteplanner.forestlabels.demo`. APK только для **ARM64**, Android 6.0+; сборка задаёт
`-p:AndroidCreatePackagePerAbi=true` и выбирает файл ARM64;
зафиксированный dependency graph и locked restore сохраняются. Ключ preview, не production. В APK проверяются подпись, отсутствие INTERNET, manifest и точные
байты SQLite. APK/SDK/ключ в Git не включаются.

После установки нажмите «Открыть» у этого demo APK: четыре квадрата
сразу находятся в начальном окне карты. Расположение совпадает со снимком
выше. Если сохранён другой масштаб, перезапуск с очищенными данными demo
возвращает начальное окно; при дальнейшем приближении подписи остаются
внутри участков. Неизвестный квадрат всегда без подписи. Demo ставится
отдельно от обычного приложения. Факт установки/взаимодействия на устройстве
следует отличать от проверки сборки и содержимого APK.

[Контракт, тесты и размер прежней маленькой фикстуры](../../forest-types.md).
Точные результаты gates, HEAD, APK и ограничения публикуются в PR #81.

Дополнительный локальный all-files terrain hook требует Chromium с CDN;
раньше CDN возвращал HTTP 403 `Domain forbidden`. Неизменённый terrain spike
проверяется отдельно hosted CI; его проверки не отключаются.
