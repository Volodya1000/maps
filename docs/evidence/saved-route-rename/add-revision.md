# P2: новая вставка получает новую ревизию

База проверки — `df2c4295fcfac2077289955b17ff0dc840e2e2db`. После удаления записи публичный `Add` сохранял `NameRevision` входного снимка. Повторная вставка того же ID с прежней R позволяла принять старый черновик A. Производственная правка — одна строка в `JsonSavedRouteStore.Add`: вставляется копия снимка с новой `Guid.NewGuid()`, независимо от входной ревизии. UI, API, схема, механизм защиты файла и архитектура не менялись.

`DeleteAndReinsertSameIdentityRejectsThePriorNameRevision` использует два независимых экземпляра хранилища: A читает существующую запись/R; B удаляет её и через публичный Add вставляет тот же ID, неся старую R; A пытается переименовать. Начальная запись задаётся JSON-фикстурой, чтобы случай `Guid.Empty` не зависел от нового поведения Add. Проверяются отказ устаревшего переименования, новая непустая R, побайтная сохранность файла, все остальные поля новой записи, тот же ID и неизменность входного снимка.

**Test-value evidence**

| Case / exact test | До исправления df2c429 | После исправления |
| --- | --- | --- |
| `DeleteAndReinsertSameIdentityRejectsThePriorNameRevision(hasRevision: False)` — Guid.Empty | Executed: detected — `Assert.False(stale.IsSaved)`, actual True | Executed: passed |
| `DeleteAndReinsertSameIdentityRejectsThePriorNameRevision(hasRevision: True)` — непустая R | Executed: detected — та же ошибка | Executed: passed |

.NET SDK 8.0.427, Release, закреплённые xUnit/VSTest из проекта. В обоих запусках тест и условия неизменны; `--no-build` не использовался:

```sh
dotnet test tests/CableRoutePlanner.Tests -c Release --no-restore --filter FullyQualifiedName~DeleteAndReinsertSameIdentityRejectsThePriorNameRevision --logger trx --results-directory artifacts/tests/add-revision-red
# exit 1: selected/executed 2, failed 2, passed 0, skipped 0.
# Однострочная правка Add, затем повторная компиляция:
dotnet test tests/CableRoutePlanner.Tests -c Release --no-restore --filter FullyQualifiedName~DeleteAndReinsertSameIdentityRejectsThePriorNameRevision --logger trx --results-directory artifacts/tests/add-revision-green
# exit 0: selected/executed 2, passed 2, failed 0, skipped 0.
```

Оба TRX разобраны XML parser: ненулевое discovery, execution и outcomes подтверждены. SHA-256 исходного test-only patch на df2c429: `4728728cca2d18c4df429d54e7ae8fcb32e8b31e38a1a2366e0f1d0fcb49b7ad`. SHA-256 неизменного блока регрессии: `a175793140cc197bb2aa8a5b8bd3e654eec2a4b7d673e3b717df15524e69d5ef`.

Полная целевая группа `dotnet test tests/CableRoutePlanner.Tests -c Release --no-restore --filter 'FullyQualifiedName~SavedRoute' --logger trx --results-directory artifacts/tests/add-revision-focused`: **94/94 PASS**, 0 skipped. В прежних тестах изменены только ожидания служебной ревизии/получение текущей ревизии через Read. Проверки ID, геометрии, точек, параметров, вариантов, метрик, legacy и ошибок сохранены. Тест восстановления повреждённого файла возвращает исходные байты, вместо новой вставки, которая теперь намеренно создаёт новую ревизию.

Итоговые SHA, полный gate, свежий CI и APK приведены в PR #85. Предыдущий APK df2c429 этого узкого исправления Add не содержит.
