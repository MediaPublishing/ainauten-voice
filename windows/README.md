# AInauten Voice für Windows

Native Windows-App mit den Funktionen der Mac-Version. C# und .NET 10, Oberfläche mit Avalonia. Spracherkennung und Textoptimierung laufen lokal. Auf Wunsch übernimmt ein selbst gewählter Cloud-Dienst die Textoptimierung, er bekommt nur Text und nie Audio.

## Voraussetzungen

Windows 10 ab Version 2004 oder Windows 11, 64 Bit (x64), mindestens 8 GB RAM (16 GB empfohlen) und rund 8 GB freier Speicher. Eine eigene Version für ARM64 gibt es nicht. Eine Grafikkarte mit Vulkan beschleunigt die Textoptimierung, nötig ist sie nicht.

## Aufbau

| Ordner | Inhalt |
|---|---|
| `src/Voice.Core` | Erkennung, Textoptimierung, Wörterbuch, Verlauf, Meetings, Wispr-Import. Läuft auch unter Linux und macOS. |
| `src/Voice.App` | Oberfläche (`UI`), Windows-Anbindung (`Platform`) und Ablauf (`AppModel.cs`) |
| `tests/Voice.Core.Tests` | Tests ohne Modelle |
| `tests/Voice.App.Tests` | Öffnet jede Seite mit erfundenen Beispieldaten |
| `tests/Voice.EndToEnd` | Echte Modelle mit synthetischer Sprache |
| `tests/Voice.WindowsCheck` | Echte App auf einem Windows-Desktop: Kürzel, Aufnahme, Einfügen in Notepad |

Modelle: Parakeet TDT 0.6B v3 (ONNX, int8) mit Silero VAD, Whisper small für die Sprachprüfung, Qwen3-4B (GGUF, Q4_K_M) für die Textoptimierung und optional Whisper large-v3 für Schweizerdeutsch. Quelle, Größe und SHA-256 jeder Datei stehen fest in `src/Voice.Core/Resources/model-manifest.json`.

## Entwickeln

```
cd windows
dotnet test tests/Voice.Core.Tests
dotnet test tests/Voice.App.Tests
dotnet run --project src/Voice.App -f net10.0-windows10.0.19041.0   # nur unter Windows
```

`VOICE_SCREENSHOTS=<Ordner>` speichert beim zweiten Test Bilder aller Seiten. `AINAUTEN_VOICE_DATA=<Ordner>` trennt Testdaten vom eigenen Profil.

Daten der installierten App liegen unter `%LOCALAPPDATA%\AInauten Voice Data`. Updates und Deinstallation lassen diesen Ordner stehen.

## Veröffentlichen

1. `Version` in `Directory.Build.props` erhöhen, in `reporting/worker.mjs` unter `RELEASED_WINDOWS_BUILDS` ergänzen und `docs/releases/windows-<Version>.md` schreiben. Den Fehlereingang vor dem Tag ausrollen, sonst lehnt er Feedback aus der neuen Version ab.
2. Tag `windows-v<Version>` pushen. Der Workflow `windows.yml` testet und baut den Installer. Danach baut ein eigener Job ohne die Testwerkzeuge neu, installiert dieses Ergebnis probeweise und legt erst dann das GitHub-Release an.

Windows-Releases werden nie als „Latest“ markiert, damit der Mac-Download vorne bleibt. Die App sucht Updates nur unter Tags mit `windows-v`. Velopack vergleicht jedes Paket mit der Prüfsumme aus dem Release.

## Unterschiede zur Mac-Version

- **Keine Codesignatur.** Für Windows gibt es noch kein Zertifikat. SmartScreen warnt deshalb beim ersten Start des Installers.
- **Feedback und Fehlerberichte** gehen ab 0.1.2 aus der App an denselben privaten Eingang wie beim Mac, aber nur einzeln nach einem Klick auf Senden. Automatische Fehlerberichte und die Übernahme von Absturzdaten gibt es unter Windows nicht.
- **Wispr-Import:** Datenbank und Einstellungen werden im selben Format wie auf dem Mac erwartet. Mit einer echten Windows-Installation von Wispr Flow ist das noch nicht geprüft.
- **Sprachprüfung:** Whisper prüft nach, wenn der erkannte Text klar in einer nicht ausgewählten Sprache steht. Die zusätzliche Prüfung für Deutsch und Englisch der Mac-App fehlt.
- **Lippenlesen** fehlt. Es ist auch auf dem Mac gesperrt.
