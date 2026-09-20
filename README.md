# osu!lazer Beatmap Updater

A Windows WPF tool that checks the local osu!lazer library for outdated beatmaps and downloads updated sets as `.osz` files.

## Requirements

- Windows
- [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) or .NET 10 SDK
- osu!lazer with an existing library
- An osu! API client ID and client secret

## Usage

1. Create an application in the [osu! OAuth settings](https://osu.ppy.sh/home/account/edit#oauth).
2. Start the application and select the folder containing `client.realm`.
3. Enter the API client ID and secret.
4. Click **Check library**.
5. Select outdated sets and click **Download selection**.
6. Import the downloaded `.osz` files into osu!lazer.

The client secret is encrypted locally with Windows DPAPI. Local-only difficulties are skipped. Existing `.osz` files are not downloaded again.

## Build

```powershell
dotnet restore
dotnet build -c Release
dotnet run
```

For a self-contained Windows build:

```powershell
dotnet publish -c Release -r win-x64 --self-contained true
```

## Notes

- The project uses WPF and currently supports Windows only.
- Beatmap data is read from a temporary copy of `client.realm`.
- Downloads use configured third-party mirrors, not osu! directly.
- Updating a set may overwrite local changes to existing online difficulties.

## License

No license file is currently included.
