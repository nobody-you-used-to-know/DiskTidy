# DiskTidy

Frees up space on Windows 11. One small file, nothing to install.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/clean-dark.png">
  <img src="docs/clean-light.png" alt="The main page of DiskTidy, with made-up sizes">
</picture>

## What it does

- Cleans temporary files, browser and app caches, logs and old Windows updates
- Removes old updates that Windows' own cleanup leaves behind
- Shows you everything first and deletes nothing until you press **Clean up**
- Leaves browser cookies, logins and history alone
- Runs your old Cleanmgr+ scripts (`.csc`)
- English and German

## How to use it

1. Download `DiskTidy.exe` from [Releases](../../releases).
2. Start it from anywhere. A USB stick works too.
3. Tick what should go and press **Clean up**.

If Windows warns you, choose **More info**, then **Run anyway**: the program isn't signed. With Smart App Control turned on, it won't start at all.

Needs Windows 11, version 22H2 or newer, and has been tried on 24H2 and 26H2. It's new, so use it at your own risk.

## Improve it

All the source code is here, under the [MIT licence](LICENSE): fork it, change it, share it.

With the [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0):

```powershell
dotnet build src/DiskTidy.csproj -c Release -o build    # makes build\DiskTidy.exe
dotnet run --project tests/Tests.csproj -c Release      # tests it on sample files
```

`src/Core` does the cleaning, `src/Ui` is the window, and all texts are in `src/Assets/strings.txt`.

## Credits

Inspired by [Cleanmgr+](https://github.com/builtbybel/CleanmgrPlus). DiskTidy is a new program, uses none of its code and isn't connected to its author or Microsoft.
