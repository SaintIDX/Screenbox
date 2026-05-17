# ScreenBoxCS — Build

## Vaatimukset
- .NET 8 SDK (https://dotnet.microsoft.com/download)
- Visual Studio 2022 tai `dotnet build`

## NuGet-paketit (automaattinen restore)
- `System.Drawing.Common` 8.0.0
- `PdfSharp` 6.1.1

## Komentoriviltä
```
dotnet restore
dotnet build -c Release
dotnet run
```

## Visual Studiosta
Avaa `ScreenBox.csproj` — VS restoraa paketit automaattisesti.

## Ikoni
Lisää oma `assets\screenbox.ico` — muuten käytetään Windows-oletusohjelmaikonia.
