# AInauten Voice: Prüfbericht

**Beta. Die praktische Gesamtabnahme ist noch nicht abgeschlossen.**

Diese Fassung wird mit der App ausgeliefert. Sie enthält keine Diktate, Namen oder lokalen Daten.

## Was geprüft wurde

- Meetings mit synthetischer deutscher Audiodatei und beiden lokalen Sprachprofilen. Zeitmarken, mögliche Aufgaben und Beschlüsse, getrennte Tonspuren, Abbruch und fehlende Freigaben wurden mit Testdaten geprüft. Die App-Tonspur wurde dabei simuliert.

- Kompatibles Einfügen in isolierte Rich-Text-Editoren ohne direkte Accessibility-Textsetter, vollständiges Lesen bei verkürztem AXValue und drei Einfügungen in Reihenfolge. Schreibgeschützte, deaktivierte und sichere Browserfelder sowie Feldwechsel werden weiterhin abgewiesen.
- Nicht eingefügter Text bleibt im Ergebnisfenster sichtbar. Der Hinweis zum manuellen Einfügen ist direkt sichtbar. Word-spezifisches Live-Verhalten bleibt unbestätigt, da Word auf dem Referenzgerät nicht installiert war.

- Begrenzte Fokus-Wiederherstellung ohne Probezeichen oder Rückgängig-Tastenkürzel, Schutz bei Zielwechsel und Abbruch sowie Erhalt von Gesten beim Ersetzen eines ungültigen Tastatur-Hooks. Getrennte Regressionen für widerrufene Zustellungsfreigaben; keine vollständige Live-Abnahme aller Apps.
- Schweizerdeutsch-Beta mit lokalem Modell und begrenzter Aufnahme-Warteschlange. Getrennte Tests für Akustik und Queue-Verhalten; kein Nachweis fehlerfreier Dialekterkennung.
- Weiterdiktieren in allen ausgewählten Audiosprachen mit automatischer Einfügung in Aufnahme-Reihenfolge. Native Prüfungen für überlappende Aufnahmen, gleichwertige Rich-Text-Darstellung, verzögerte Cursor-Rückmeldung sowie Schutz nach Feldwechsel, Cursorwechsel und Abbruch. Ein lokaler praktischer Nutzertest war positiv; keine vollständige Abnahme aller Ziel-Apps.
- Automatisierte Vertragsfälle für Spracherkennung, Textoptimierung, Wörterbuch, Wispr-Flow-Import, Zwischenablage, Kürzel und Verlauf.
- Deutsch, Englisch und Sprachwechsel mit reproduzierbaren synthetischen Fällen und öffentlichen FLEURS-Sprachaufnahmen.
- Deutsche und englische Oberfläche mit direktem Sprachwechsel, unveränderten Diktatsprachen und lokalisierten Menü- und Bedienelementen.
- Native Oberfläche, lokale Modelle und einzelne Einfügeziele auf einem Apple-Silicon-Mac mit macOS 27.
- Schnellere lokale Textoptimierung mit unveränderten Wortschutzregeln und identischen Ausgaben in elf Textfällen eines sechsfachen Vergleichs; kein allgemeiner Geschwindigkeitsnachweis.
- App-Signatur, eingebettete App im DMG und Download.
- Gebündelte deutsche und englische Sprachdateien ohne Zugriff auf einen Entwicklungsordner; kontrollierter Rückfall bei fehlenden Sprachdateien.
- Geschützte Cloud-Empfängerfreigabe, Grenzen für Einstellungsdateien und Fehlermeldungen, sichere Entwicklungs-Dateinamen.

## Was lokal bleibt

- Audio wird nur im Arbeitsspeicher verarbeitet.
- Einstellungen, Wörterbuch und Verlauf liegen auf deinem Mac, API-Schlüssel im macOS-Schlüsselbund.
- Verbindungen nach außen:
  - der einmalige Modell-Download;
  - die Updateprüfung;
  - die Cloud-Optimierung, nur wenn du sie ausdrücklich einschaltest;
  - Fehlerberichte, nur nach deiner Zustimmung.

## Meetings in 0.1.28

- Automatisierte Fälle: Ein abgelehnter Abschnitt wird als Lücke markiert, der Rest des Meetings bleibt erhalten. Wird gar nichts erkannt, meldet Voice weiterhin einen Fehler.
- Praktisch geprüft auf einem Apple-Silicon-Mac mit der Vorversion 0.1.27: kurze Aufnahmen mit Mikrofon sowie mit Mikrofon und App-Ton. Echte Videokonferenzen und lange Live-Aufnahmen sind nicht praktisch abgenommen.

## Offene Grenzen

- Meetings unterscheiden Tonquellen. Eine Quelle kann mehrere Personen oder Browser-Tabs enthalten. Die Zeitmarken sind Näherungen. Bitte prüfe die markierten Sätze am Transkript. Die Mitschrift bleibt bis zum Verwerfen oder Beenden im Speicher. Kopieren überträgt sie in die Systemzwischenablage. Speichere vertrauliche Protokolle in einem geeigneten lokalen Ordner.

- Keine vollständige praktische Abnahme für alle Mikrofone, Apps, langen Aufnahmen und macOS-Versionen.
- macOS 14 ist das Build-Ziel, getestet wurde bisher auf neueren Versionen.
- Namen und Fachbegriffe können Fehler enthalten. Die Optimierung ersetzt keine inhaltliche Prüfung.
- Veröffentlichte Pakete ab 0.1.20 verwenden Apple Developer ID, aktive Bibliotheksvalidierung und Apple-Notarisierung. Die frühere Bibliotheksvalidierungs-Ausnahme ist entfernt. Notarisierung ersetzt keine vollständige praktische Abnahme aller Ziel-Apps.
- Kompatibles Einfügen verwendet kurz die systemweite Zwischenablage. Die Option ist bei neuen Installationen eingeschaltet und lässt sich unter Datenschutz ausschalten. Andere lokale Apps können den kurzzeitig abgelegten Text lesen. Gespeicherte Einstellungen bleiben erhalten; ohne die Option werden nicht direkt unterstützte Textfelder nicht automatisch befüllt.
- Lippenlesen ist im Release vorübergehend gesperrt, bis eine signierte und isolierte Laufzeit verfügbar ist. Mikrofondiktate sind davon nicht betroffen.
