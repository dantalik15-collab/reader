# Reader

Настольный PDF-ридер на C#, Avalonia и PDFium для Windows x64 и Linux x64.

## Запуск из исходников

Установите .NET 10 SDK и выполните в папке проекта:

```sh
dotnet run --project Reader.csproj
```

Кнопка **Открыть PDF…** на верхней панели или **Ctrl+O** открывает системное окно выбора файла. Выбранная книга появляется в том же окне. Чтобы перейти к странице, введите её номер в нижней панели и нажмите Enter.

Сверху доступны палитры «Графит», «Бумага» и «Оригинал», масштаб от 50 до 300% и режим «По ширине». Масштаб также меняется сочетанием Ctrl и колеса мыши. Палитра сохраняется между запусками. Цветовой фильтр действует на всю страницу, включая фотографии.

## Сборка для Windows x64

```sh
dotnet publish Reader.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true
```

Файл для запуска появится в `bin/Release/net10.0/win-x64/publish/Reader.exe`.
