# AInauten Voice

**Sprechen statt tippen. Lokal auf deinem Mac.**

Kürzel halten, sprechen, loslassen. AInauten Voice schreibt deinen Text in das aktive Feld und optimiert Satzzeichen und Schreibweise. Spracherkennung und Textoptimierung laufen auf deinem Mac.

**[Beta herunterladen](https://voice.ainauten.com/)** · [Installation](#installation) · [Mit einem Agent installieren](#mit-einem-agent-installieren) · [Windows-Beta](#windows)

## In 36 Sekunden erklärt

https://github.com/user-attachments/assets/bf5a39be-fa37-4d6b-8ff7-f2203b581335

*Deutsch, mit Ton. Die Videografiken zeigen die Bedienung mit Beispieldaten.*

## Installation

1. [Beta herunterladen](https://voice.ainauten.com/), das DMG öffnen und **AInauten Voice.app** nach **Programme** ziehen.
2. App öffnen und die Einrichtung durchlaufen: Modelle laden, Sprache wählen, Mikrofon und Bedienungshilfen erlauben.
3. Probediktat testen. Vergleiche den erkannten Text mit der formatierten Ausgabe und prüfe auf Wunsch das Einfügen im lokalen Testfeld. Danach den Cursor in ein Textfeld setzen und mit deinem Kürzel diktieren.

**Apple-signiert und notarisiert:** Ziehe die App nach Programme und öffne sie dort. macOS kann den ersten Start einer heruntergeladenen App bestätigen lassen. [Installationsanleitung](https://voice.ainauten.com/installation.html), auch offline im DMG unter **00 - ZUERST LESEN.html**.

**Du brauchst:** einen Mac mit Apple Silicon und macOS 14 oder neuer (Build-Ziel; getestet bisher auf neueren macOS-Versionen) sowie rund 8 GB freien Speicher. Die Modelle (etwa 3 GB) werden einmalig von Hugging Face geladen, danach diktierst du lokal und offline.

## Windows

Die Beta für Windows 10 (ab Version 2004) und Windows 11 (64 Bit) liegt bei den [GitHub-Releases](https://github.com/MediaPublishing/ainauten-voice/releases/tag/windows-v0.1.1), mit [Anleitung auf voice.ainauten.com](https://voice.ainauten.com/windows). Sie kann diktieren, Text aufbereiten, Meetings und Dateien transkribieren und aktualisiert sich selbst. Der Installer ist noch nicht signiert, deshalb warnt Windows beim ersten Start. [Installation und Unterschiede zum Mac](windows/README.md).

## Was die App kann

- **In anderen Apps diktieren:** Kürzel halten oder freihändig starten. Esc bricht ab.
- **Text passend aufbereiten:** Original, Optimiert, E-Mail oder Chat, auch automatisch je App.
- **Wörterbuch bearbeiten:** Namen, Fachbegriffe und eigene Ersetzungen ergänzen.
- **Meetings:** Nimm mit Zustimmung aller Beteiligten bis zu 90 Minuten über das Mikrofon auf oder importiere eine Audio- oder Videodatei. Ab macOS 14.2 kannst du nach Freigabe den Ton eines einzelnen Audioprozesses ergänzen. Nutze Kopfhörer und schließe andere Tabs mit Ton. Prüfe die markierten Zitate, möglichen Aufgaben und Beschlüsse im Transkript. Speichere das Protokoll bei Bedarf als Markdown. Es gibt keine automatische Speicherung im Verlauf und keine Cloud-Verarbeitung. Zeitmarken kennzeichnen Abschnitte, die Quellen unterscheiden keine einzelnen Personen. Die Idee stammt von [Biscotti von Steve Cosman](https://github.com/scosman/Biscotti). Die Umsetzung in Voice ist eigenständig.
- **Audio und Video transkribieren:** MP4, MOV und gängige Audioformate bis 20 Minuten direkt auswählen, Text lokal erkennen, kopieren oder als TXT sichern. Ziehe mehrere Dateien gleichzeitig ins Fenster und öffne frühere Transkripte im Dateiverlauf.
- **Wispr Flow importieren:** Unterstützte Wörter, Ersetzungen, Sprachen und Kürzel übernehmen.
- **Diktate wiederfinden:** Im lokalen Verlauf suchen, kopieren und als Favorit speichern.
- **Nutzung sehen:** Gesprochene Wörter, Aufnahmezeit und Sprechgeschwindigkeit.
- **Deutsch oder Englisch verwenden:** Die Oberfläche folgt deiner Systemsprache; unter **Einstellungen → Diktieren → Oberflächensprache** kannst du sie direkt wechseln. Deine Diktatsprachen bleiben erhalten.
- **Schweizerdeutsch sprechen (Beta):** Mundart lokal erkennen und hochdeutschen Text erhalten. Optionales Zusatzmodell, keine Dialektauswahl. [Einrichtung und Grenzen](native/docs/swiss-german-beta.md).
- **Während der Verarbeitung weiterdiktieren:** In allen ausgewählten Audiosprachen weiter aufnehmen. Fertige Texte werden im ursprünglichen, unveränderten Feld automatisch in Aufnahmereihenfolge eingefügt. [Verhalten und Grenzen](native/docs/queued-dictation.md).
- **Automatisch aktualisieren:** Signierte Updates im Hintergrund laden, beim Beenden installieren.

![AInauten Voice: Übersicht mit Verlauf und Nutzungsstatistik](site/assets/screenshots/overview.png)

| Wörterbuch | Statistik |
|---|---|
| ![Bearbeitbares Wörterbuch](site/assets/screenshots/dictionary.png) | ![Nutzungsstatistik](site/assets/screenshots/statistics.png) |

*Echte App-Oberflächen aus der Vorschau. Texte und Nutzungszahlen sind Beispieldaten.*

## Mit einem Agent installieren

Kopiere diesen Auftrag in deinen Agent:

> Installiere AInauten Voice auf meinem Mac. Lies zuerst AGENTS.md und docs/agent-installation.md im Repository https://github.com/MediaPublishing/ainauten-voice. Verwende die veröffentlichte Beta und erhalte bestehende Einstellungen.

Mikrofon, Bedienungshilfen und den ersten macOS-Start bestätigst du selbst. [Details zur Agent-Installation](docs/agent-installation.md).

## Deine Daten

Audio bleibt auf deinem Mac und wird nicht dauerhaft gespeichert. Den lokalen Textverlauf kannst du ausschalten. Cloud-Textoptimierung ist optional und standardmäßig aus. Kompatibles Einfügen ist bei neuen Installationen eingeschaltet und verwendet kurz die systemweite Zwischenablage, die andere lokale Apps lesen können. Unter Datenschutz kannst du es ausschalten; gespeicherte Einstellungen bleiben erhalten. Lippenlesen ist vorübergehend gesperrt, bis eine signierte und isolierte Laufzeit verfügbar ist.

<details>
<summary>Für Entwickler: Technik, Versionsstand und Lizenz</summary>

Die native App verwendet SwiftUI/AppKit, FluidAudio mit Parakeet v3 und eingebettetes llama.cpp mit Qwen3-4B. [Entwicklungsanleitung](native/README.md) · [Prüfbericht](native/docs/verification-report.md) · [Website entwickeln](site/README.md).

Der öffentliche Download ist Beta **0.1.27, Build 34**, mit signierten automatischen Updates. Die Automatik ist standardmäßig aktiv und lässt sich unter **Einstellungen → Updates** ausschalten. Ältere Apps ohne Updater müssen einmalig durch den aktuellen Download ersetzt werden. Manuelle Fehlerberichte sind unter **Hilfe** verfügbar und gehen nach deiner Bestätigung an den privaten Eingang. Forschungsmodelle und automatische Fehlerübermittlung bleiben standardmäßig aus. Ein Git-Push allein verteilt kein App-Update. [Installations- und Updatehinweise](docs/agent-installation.md#updates-und-entwicklungsbuilds).

Der Quellcode ist öffentlich einsehbar. Für den eigenen App-Code wurde bislang keine Open-Source-Lizenz erteilt; alle Rechte bleiben vorbehalten. Abhängigkeiten und Modelle haben eigene Lizenzen. [Lizenznachweise](native/Resources/Licenses/NOTICE.md) · [Forschungsmodell-Lizenzen](native/lipreading_runtime/licenses/NOTICE-Research-Models.txt).

</details>

Entwickelt von [AInauten](https://www.ainauten.com/). AInauten Voice ist ein eigenständiges Projekt ohne Verbindung zu Wispr. Wispr Flow ist eine Marke ihres Inhabers.

Fehler und Ideen: [Issue anlegen](https://github.com/MediaPublishing/ainauten-voice/issues/new/choose). Sicherheitslücken bitte [privat melden](https://github.com/MediaPublishing/ainauten-voice/security/advisories/new).

### Sicherheitsänderungen im Quellcode

Der öffentliche Download **0.1.27 (34)** ist mit Apple Developer ID signiert und von Apple notarisiert. Die Bibliotheksvalidierung ist aktiv; die frühere Ausnahme ist entfernt. Kompatibles Einfügen über die systemweite Zwischenablage ist bei neuen Installationen standardmäßig aktiv. Andere lokale Apps können den kurzzeitig dort abgelegten Text lesen. Die Option lässt sich unter Datenschutz ausschalten; bestehende Einstellungen, einschließlich Abschaltungen, bleiben erhalten. Ohne diese Option benötigen nicht direkt unterstützte Felder bewusstes Kopieren. Die Update-Signaturen bleiben geprüft. Der gesonderte Apple-Release-Weg verlangt weiterhin Developer ID, aktive Bibliotheksvalidierung und Notarisierung. [Details](native/docs/security-followup-2026-10-06.md).

Die Diktatsprachen werden ab 0.1.14 bei der Erkennung berücksichtigt. Bei auffälligen Sprachabweichungen prüft ein mitgeliefertes lokales Whisper-Modell das Originalaudio erneut. [Verhalten und Grenzen der Sprachwahl](native/docs/speech-language-selection.md).
