<div align="center">

# Axel Cleaner

**Максимальная очистка Windows. Без вранья про «ускорение на 300 %».**

Чистильщик, а не «оптимизатор»: удаляет мусор, снимает фоновую нагрузку
и честно показывает, сколько места освободилось на самом деле.

<br>

### [⬇️ Скачать Axel Cleaner.exe](https://github.com/PREDATTORRGGDR/AxelCreaner/releases/latest/download/AxelCleaner.exe)

**Один файл · 60 МБ · ничего устанавливать не нужно**

<br>

![Windows 10 / 11](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4?style=for-the-badge&logo=windows&logoColor=white)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?style=for-the-badge&logo=dotnet&logoColor=white)
![Без зависимостей](https://img.shields.io/badge/зависимостей-0-B4EE5B?style=for-the-badge)
[![Загрузки](https://img.shields.io/github/downloads/PREDATTORRGGDR/AxelCreaner/total?style=for-the-badge&color=F3C63A&label=скачиваний)](https://github.com/PREDATTORRGGDR/AxelCreaner/releases)

<br>

<img src="docs/dashboard.png" alt="Axel Cleaner — панель" width="900">

</div>

<br>

## Как запустить

1. Скачайте **[Axel Cleaner.exe](https://github.com/PREDATTORRGGDR/AxelCreaner/releases/latest/download/AxelCleaner.exe)**
2. Запустите. Ничего распаковывать и устанавливать не нужно
3. Подтвердите запрос прав администратора

> **SmartScreen покажет «Неизвестный издатель»** — файл не подписан сертификатом.
> Нажмите «Подробнее» → «Выполнить в любом случае».
>
> **Первый запуск занимает 5–15 секунд** — распаковывается встроенный .NET.
> Дальше открывается мгновенно.
>
> Без прав администратора программа тоже работает, но системные папки, службы
> и реестр `HKLM` будут недоступны — об этом написано прямо в шапке окна.

<br>

## Что чистит

<table>
<tr><td width="50%" valign="top">

**Windows**
`%TEMP%` · `Windows\Temp` · корзина · кэш эскизов и значков · отчёты об ошибках ·
дампы после BSOD · кэш шрифтов · Prefetch · DNS · буфер обмена

**Логи и отчёты**
CBS/DISM · `System32\LogFiles` · журналы событий · SleepStudy

**Обновления и установщики**
кэш Центра обновления · оптимизация доставки · **сжатие WinSxS** ·
**`Windows.old`** · остатки установщиков

**Графика и шейдеры**
D3DSCache · NVIDIA DXCache/GLCache · AMD · Intel ·
Steam shadercache · Epic · Battle.net

</td><td width="50%" valign="top">

**Браузеры**
Chrome · Edge · Brave · Opera · Opera GX · Vivaldi · Yandex · Chromium ·
Firefox · Waterfox · LibreWolf · Tor
Все профили находятся автоматически. Кэш, история и cookie — три отдельных пункта.

**Приложения**
Discord · Spotify · Teams · Slack · Zoom · Telegram · Adobe · Office · Steam · OBS

**Разработка**
npm · yarn · pnpm · pip · NuGet · Gradle · Maven · Go · Cargo ·
Visual Studio · VS Code · Cursor · JetBrains · Unity

**Следы работы**
недавние документы · списки переходов · история `Win+R` и поиска

</td></tr>
</table>

У каждой категории — метка риска и строка **«что вы теряете»**.
По умолчанию отмечено только безопасное.

<br>

## Что ускоряет систему

Очистка диска возвращает **место**, а не скорость. Скорость дают другие разделы —
и программа говорит это прямым текстом на главном экране, а не продаёт мнимый прирост.

| Раздел | Что делает |
|---|---|
| **Автозагрузка** | `Run` (HKLM/HKCU, 64- и 32-бит) и обе папки автозагрузки. Переключение через флаг `StartupApproved` — тот же механизм, что в диспетчере задач. Программа не удаляется, а перестаёт стартовать |
| **Службы** | Полный список плюс 60 разобранных рекомендаций с объяснением, что сломается. Советует «Вручную», а не «Отключена». ~45 критичных служб защищены и не отключаются вообще |
| **Планировщик** | Сборщики телеметрии и фоновые автообновления, которые просыпаются по расписанию и нагружают диск в простое |
| **Настройки системы** | 16 переключателей: телеметрия, фоновые приложения, Game DVR, виджеты, гибернация, `NtfsDisableLastAccessUpdate`, приоритет активного окна. Пункты с измеримым эффектом помечены отдельно |
| **Реестр** | 9 проверок. Срабатывают, только когда файл **доказуемо** отсутствует. Прироста скорости не даёт и не обещает — это уборка |

<br>

## Безопасность

- **`PathGuard`** — белый список корней, внутри которых вообще возможно удаление.
  Проверка дважды: при сканировании и повторно прямо перед `File.Delete`.
  Документы, Рабочий стол, Загрузки, OneDrive, `WinSxS`, `System32\config` закрыты жёстко
- **Не идёт по junction и symlink** — классическая причина, по которой клинеры удаляют не то
- **Карантин** для необратимых категорий: 14 дней, восстановление по исходным путям.
  Освобождённое на диске и перемещённое в карантин — **два разных числа** в отчёте
- **Занятые файлы** — три подхода: удаление, повтор через паузу, очередь на удаление
  при перезагрузке. В отчёте видно, какая программа держит файл (Restart Manager)
- **Резервная копия перед каждой необратимой операцией** — `.reg`, JSON-снимок
  или точка восстановления
- **Подтверждение с перечнем** того, что будет затронуто, а не «Вы уверены?»

<br>

## Чего программа не делает

- Не обещает прироста скорости от чистки реестра — его нет
- Не дефрагментирует SSD
- Не чистит Prefetch по умолчанию (пункт есть, но выключен и подписан честно)
- Не удаляет записи автозагрузки — только отключает обратимым флагом
- Не ставит свою службу, не лезет в автозагрузку, не обновляется в фоне
- Не показывает рекламу и не просит денег

<br>

## Сборка из исходников

Нужен [.NET SDK 10](https://dotnet.microsoft.com/download). Внешних NuGet-зависимостей нет.

```bash
git clone https://github.com/PREDATTORRGGDR/AxelCreaner.git
cd AxelCreaner
dotnet publish src/AxelCleaner/AxelCleaner.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o dist
```

Иконка пересобирается из фонового изображения:

```bash
powershell -ExecutionPolicy Bypass -File tools/make-icon.ps1
```

<br>

## Структура

```
src/AxelCleaner/
  Core/
    Infrastructure/   MVVM, логирование, P/Invoke, запуск процессов, пути
    Safety/           PathGuard, BackupManager
    Cleaning/         CleanTarget, CleanEngine, CleanerCatalog,
                      BrowserProfiles, RegistryCleaner
    Tuning/           StartupManager, ServiceManager, ScheduledTaskManager,
                      TweakCatalog, MemoryOptimizer, SystemProbe
  ViewModels/         по одной модели на раздел
  Views/              XAML-страницы, стеклянный диалог, конвертеры
  Themes/Glass.xaml   дизайн-система
  Assets/             фоновое изображение и иконка
```

Подробное исследование того, что реально чистят CCleaner, BleachBit и Wise,
и что из этого даёт прирост — в **[RESEARCH.md](RESEARCH.md)**.

<br>

## Лицензия

[MIT](LICENSE)
