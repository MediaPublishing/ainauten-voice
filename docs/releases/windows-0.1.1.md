# AInauten Voice für Windows 0.1.1 (Beta)

Diese Version behebt Fehler, die eine kritische Prüfung der ersten Beta gefunden hat. Wir empfehlen sie allen, die 0.1.0 installiert haben.

## Installieren

Wer 0.1.0 hat, bekommt das Update automatisch oder unter **Einstellungen › Updates**. Wenn automatische Updates ausgeschaltet sind, wähle dort nach der Suche **Installieren und neu starten**.

Neu auf dem PC: **AInautenVoice-win-Setup.exe** unten herunterladen und starten. Der Installer ist noch nicht signiert. Windows zeigt deshalb „Der Computer wurde durch Windows geschützt“. Vergleiche bei Bedarf die Prüfsumme mit `SHA256SUMS.txt` und wähle dann **Weitere Informationen** und **Trotzdem ausführen**. Eine eigene Version für ARM64 gibt es nicht.

## Einfügen und Tastenkürzel

- Direkt vor dem Einfügen prüft die App noch einmal, ob dasselbe Textfeld aktiv ist. Ist das unklar oder ein Passwortfeld, fügt sie nichts ein und zeigt den Text zum Kopieren.
- Die Zwischenablage wird vollständiger wiederhergestellt, auch mit Bildern aus Office und den Markierungen von Passwortmanagern.
- Ist das Einfügen über die Zwischenablage ausgeschaltet, kopiert die App auch bei Problemen nur noch auf Klick.
- Tasten bleiben nach dem Aufnehmen eines Kürzels, nach dem Sperren des PCs oder nach dem Ruhezustand nicht mehr hängen.

## Text

- Klammern, Anführungszeichen, Minuszeichen und Währungen bleiben bei der Textoptimierung erhalten.
- Ein einzelner Gedankenstrich führt nicht mehr zu doppelten Wörtern.

## Meetings, Dateien und Updates

- Ein Fehler in einem Abschnitt verwirft nicht mehr das ganze Meeting. Die Stelle ist im Text markiert.
- Vor dem Verwerfen einer Aufnahme und vor dem Beenden fragt die App nach.
- Von Hand geladene Updates werden auch dann beim Beenden installiert, wenn automatische Updates ausgeschaltet sind.
- Beschädigte Einstellungen verhindern den Start nicht mehr.
- Die Datenschutzseite zeigt klar an, ob ein Cloud-Dienst eingeschaltet ist.

## English

This version fixes problems that a critical review of the first beta found. We recommend it to everyone who installed 0.1.0. The app checks the text field again right before it inserts text, restores the clipboard more completely, keeps brackets, quotes, minus signs and currencies, and no longer loses a whole meeting when one section fails. Version 0.1.0 updates itself or under **Settings › Updates**. The installer is not signed yet, so Windows SmartScreen shows a warning.
