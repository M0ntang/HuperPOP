# HuperPOP v1 — Отчёт о TDD и проверке работоспособности

## 1. Обзор
Отчёт фиксирует результаты модульного (unit) и сквозного (E2E Win32 + IPC + UIA) тестирования оконного менеджера **HuperPOP** для Windows 11.

## 2. Покрытые пользовательские сценарии
1. **Два окна рядом + пролистывание в длину (`Alt + колесико`)**: два окна по умолчанию делят рабочую область по 50% с точным зазором `GapsIn = 10` без наложений и 1px швов на нечётной ширине экрана; 3-е, 4-е и следующие окна продлевают ленту без сжатия существующих окон и плавно прокручиваются.
2. **Бесконечный рабочий стол (`InfiniteCanvas2D`) + раскладки Hyprland (`Dwindle`, `Monocle`)**: произвольные 2D-координаты панорамирования `(ScrollX, ScrollY) ∈ (-∞, +∞)`, безопасная парковка далёких окон.
3. **Кастомные рабочие столы (`Alt+1..9`) и Scratchpad (`Alt+S`)**: переключение столов с парковкой неактивных окон с сохранением их ширины/высоты, перенос окон, закреплённые (`Pin`) окна и карманный Scratchpad.
4. **Windows 11 Fluent Док и живое управление окнами**: проверка через Win32 `DWMWA_EXTENDED_FRAME_BOUNDS`, `NamedPipeIpc`, `System.Windows.Automation` (UIA) и `WindowRescueGuard`.

## 3. История прохождения TDD-цикла
- **RED (`adb0c49`)**: добавлены 34+ модульных теста в `tests/HuperPOP.Tests/`; сборка упала из-за отсутствия реализации `HuperPOP.Core`.
- **GREEN (`316605e`)**: реализованы все движки раскладок, `WorkspaceManager`, `WindowEligibilityEvaluator` и `SpringAnimator`; пройдено **37 / 37** unit-тестов.
- **Win32 & Fluent App (`41d1483`, `de990b1`)**: реализованы нативный Win32/DWM движок, перехватчики клавиатуры/мыши, `DwmFlush` цикл и 5 окон Windows 11 Fluent.
- **Live E2E GREEN**: добавлен сквозной тест `LiveSandboxE2ETests.cs`, в ходе которого были пойманы и устранены 2 реальных UI/UX бага (`SettingsFlyoutWindow` `ValueChanged` до завершения `InitializeComponent`, и `private` ViewModel-записи, блокировавшие XAML-привязку + `MinimapHostControl` UIA peer). После исправлений пройдены **38 / 38** тестов.

## 4. Итоговые результаты тестов и покрытия
- Команда: `. .\scripts\dotnet-env.ps1; dotnet test HuperPOP.sln -c Release --no-build --logger "console;verbosity=normal" --collect:"XPlat Code Coverage"`
- Результат: **38 пройдено, 0 не пройдено, 0 пропущено** (`8.15s`).
- Покрытие `HuperPOP.Core` (`coverlet` Cobertura): **84.4% Line**, **70.7% Branch**.

| Набор тестов | Тип | Кол-во | Результат | Что гарантирует |
|---|---|---|---|---|
| `GeometryFrameCompensationTests` | Unit | 2 | PASS | Компенсация 7px невидимых границ Windows 11, пересечения и `Deflate` |
| `ScrollStripLayoutTests` | Unit | 5 | PASS | Точная 2-up раскладка, нулевой шов при нечётной ширине, стекирование, скролл ленты |
| `InfiniteCanvasLayoutTests` | Unit | 2 | PASS | Бесконечные 2D-координаты, отсутствие наложений при спавне окон |
| `DwindleLayoutTests` | Unit | 2 | PASS | Бинарная спираль Dwindle и полноразмерный Monocle |
| `SpringAnimatorTests` + `RulesAndBezierTests` | Unit | 6 | PASS | Стабильность sub-stepping пружины, `HyprBezier`, `Snappy`, `Instant`, правила окон |
| `WindowEligibilityTests` | Unit | 2 | PASS | Фильтрация скрытых/cloaked/tool окон, префикс песочницы, авто-float |
| `WorkspaceManagerTests` + `WorkspaceNavigationAndModesTests` + `ScrollStripEdgeCasesTests` + `HuperConfigTests` | Unit | 18 | PASS | Столы 1..9, парковка с сохранением размеров, Scratchpad, Pin, цикл ширин и раскладок |
| `LiveSandboxE2ETests` | E2E (Win32 + IPC + UIA) | 1 | PASS | Живой запуск `HuperPOP.exe`, реальное тайлинг-позиционирование, Док в UIA, скролл, смена столов, 2D-панорама и спасение окон при выходе |
