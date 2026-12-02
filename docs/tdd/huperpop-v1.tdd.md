# HuperPOP v2 — Отчёт о TDD и проверке работоспособности

## 1. Обзор
Отчёт фиксирует результаты модульного (unit) и сквозного (E2E Win32 + `AnimationMode.Spring` + IPC + UIA) тестирования оконного менеджера **HuperPOP v2** для Windows 11.

## 2. Покрытые пользовательские сценарии
1. **Полный экран для 1 окна и нулевые зазоры (`GapsIn = 0, GapsOut = 0`)**: одно окно на рабочем столе растягивается на 100% рабочей области без нижнего дока и промежутков; при появлении 2-го окна оба располагаются ровно 50% / 50% стык в стык; при закрытии/переводе 2-го окна в плавающий режим 1-е окно снова растягивается на весь экран.
2. **Пролистывание в длину (`Alt + колесико`) и бесконечный 2D рабочий стол**: 3+ окон продлевают ленту без сжатия, пролистываются с VSync-пружиной (`DwmFlush`).
3. **Точная адаптация окон и защита от зависаний/UIPI**: игнорирование `WS_CHILD` и `Chrome Legacy Window`, авто-float нерастягиваемых окон (`!HasMaximizeBox`, `AmneziaVPN`, `MINMAXINFO`), синхронный `SW_RESTORE` перед пересчётом DWM-границ, периодическая реконсиляция, безопасный пропуск `Ctrl+Alt` / `Win+Alt`.
4. **Меню летающих приложений и настроек (`Alt + M`)**: нативное Fluent-окно для добавления процессов/`.exe` в список летающих окон и переключения открытых приложений в 1 клик, проверяемое через UIA.
5. **Чистая рамка активного окна**: нативный Windows 11 `DWMWA_BORDER_COLOR` без кривого WPF-оверлея.

## 3. Итоговые результаты тестов
- Команда: `. .\scripts\dotnet-env.ps1; dotnet test HuperPOP.sln -c Release --logger "console;verbosity=normal"`
- Результат: **41 пройдено, 0 не пройдено, 0 пропущено**.

| Набор тестов | Тип | Кол-во | Результат | Что гарантирует |
|---|---|---|---|---|
| `GeometryFrameCompensationTests` | Unit | 2 | PASS | Компенсация невидимых границ Windows 11, пересечения и `Deflate` |
| `ScrollStripLayoutTests` | Unit | 7 | PASS | Растягивание 1 окна на 100%, 2 окна 50/50 без швов, стекирование, скролл ленты |
| `InfiniteCanvasLayoutTests` | Unit | 2 | PASS | Бесконечные 2D-координаты, отсутствие наложений |
| `DwindleLayoutTests` | Unit | 2 | PASS | Бинарная спираль Dwindle и полноразмерный Monocle |
| `SpringAnimatorTests` + `RulesAndBezierTests` | Unit | 6 | PASS | Пружинная физика, `HyprBezier`, `Snappy`, `Instant`, правила окон |
| `WindowEligibilityTests` | Unit | 2 | PASS | Игнорирование `WS_CHILD`/`Chrome Legacy Window`, авто-float `AmneziaVPN`/`!HasMaximizeBox`, `FloatingApps` |
| `WorkspaceManagerTests` + `WorkspaceNavigationAndModesTests` + `ScrollStripEdgeCasesTests` + `HuperConfigTests` | Unit | 19 | PASS | Авторастягивание при уходе 2-го окна, живое переключение `ApplyFloatingAppsPolicy`, столы 1..9, Scratchpad |
| `LiveSandboxE2ETests` | E2E (Spring + Win32 + IPC + UIA) | 1 | PASS | Живой `HuperPOP.exe` с `AnimationMode.Spring`: отсутствие дока и оверлея, 100% растяжка 1 окна, 0px зазор при 2 окнах, возврат к 100% при float 2-го, меню `ControlMenuWindow` в UIA, скролл 4 окон, пресеты 3 колонки и сетка 2×2, живой синхронный `pairresize`, follow-on-move + MRU `historyback`/`historyforward`, парковка и спасение при выходе |

---

## 4. Обновление HuperPOP v3

### Что добавлено и проверено в v3
- **Скругление углов и Z-порядок**: плавающие/Scratchpad окна получают `DWMWCP_ROUND` и `HWND_TOPMOST` (всегда поверх), а тайловые/полноэкранные — `DWMWCP_DONOTROUND` и `HWND_NOTOPMOST` (`WindowPositioner.SyncCornerAndZOrder`).
- **Плавная прокрутка**: `WheelScrollStepPx = 360`, `ScrollSpringStiffness = 220.0`, `ScrollSpringDamping = 29.6`, удалён `SWP_NOCOPYBITS`, добавлен `SWP_NOSIZE` при чистой трансляции.
- **Фокус по наведению и стрелки**: `EnableFocusFollowsMouse` (35 мс троттлинг `HoverPoint` с `WindowFromPoint` + `GetAncestor(GA_ROOT)`, без автопрокрутки ленты) + `Alt + Left / Right`.
- **MRU-история столов**: `Alt + XBUTTON1 / XBUTTON2` перемещает по рабочим столам в порядке использования (`SwitchWorkspaceHistoryBack` / `Forward`).
- **Быстрый float и удаление `Alt + Q`**: добавлено `Ctrl + Shift + Space` для переключения плавающего режима; `Alt + Q` удалено полностью.
- **Синхронный живой ресайз**: перетаскивание границы тайлового окна (`MoveSizeStarted` + `LocationChanged` -> `ResizePairedColumnWidth` с `skipHwnd`) и `Alt + ПКМ` мгновенно подгоняют соседнее окно в реальном времени.
- **Follow-on-move (`Alt + Shift + 1..9`)** и **пресеты столбцов/сетки (`Ctrl + Alt + 1..4`)** с `Grid2x2LayoutEngine` (2 строки × 2 столбца).

### Итоги проверки v3
- Команда: `. .\scripts\dotnet-env.ps1; dotnet test HuperPOP.sln -c Release --no-build --logger "console;verbosity=normal" --collect:"XPlat Code Coverage"`
- Результат: **49 пройдено, 0 не пройдено, 0 пропущено**.
- Покрытие `HuperPOP.Core`: **84.77% Line** / **72.60% Branch**.
- Однофайловый релиз: `dist\HuperPOP.exe` (**771 630 байт**).
