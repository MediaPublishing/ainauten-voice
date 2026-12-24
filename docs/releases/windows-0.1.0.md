# AInauten Voice für Windows 0.1.0 (Beta)

Kürzel halten, sprechen, loslassen: Der Text steht am Cursor. Die erste Windows-Version bringt die Funktionen der Mac-App auf Windows 10 (ab Version 2004) und Windows 11, 64 Bit.

## Installieren

1. **AInautenVoice-win-Setup.exe** unten herunterladen und starten.
2. Der Installer ist noch nicht signiert. Windows zeigt deshalb „Der Computer wurde durch Windows geschützt“. Vergleiche bei Bedarf die Prüfsumme mit `SHA256SUMS.txt` und wähle dann **Weitere Informationen** und **Trotzdem ausführen**.
3. In der Einrichtung die Modelle laden (einmalig 3,4 GB), Sprachen wählen und ein Probediktat sprechen.

Standardkürzel: **Strg + Alt + Leertaste** halten. Zweimal kurz drücken nimmt freihändig auf, Esc bricht ab.

## Was drin ist

- Diktieren in anderen Apps, freihändig oder per Halten, auch während das letzte Diktat noch verarbeitet wird
- Stile Original, Optimiert, E-Mail und Chat, auch pro App
- Wörterbuch mit Ersetzungen und CSV-Import, Verlauf, Statistik
- Meetings bis 90 Minuten mit Mikrofon und auf Wunsch dem Ton einer App, Export als Markdown
- Audio- und Videodateien bis 20 Minuten, Schweizerdeutsch (Beta), Import aus Wispr Flow
- Automatische Updates

Audio bleibt auf deinem PC. Cloud-Textoptimierung ist optional und ausgeschaltet.

## Gut zu wissen

Ohne Grafikkarte rechnet der Prozessor. Auf einem Testrechner mit vier Kernen dauerte die Textoptimierung nach einem Diktat von zehn Sekunden 4 bis 11 Sekunden, nach 39 Sekunden bis zu 27 Sekunden. Der Stil „Original“ kommt ohne sie aus. In Programme, die als Administrator laufen, kann die App nichts einfügen. Der Wispr-Import ist noch nicht mit einer echten Windows-Installation von Wispr Flow geprüft.

## English

Hold **Ctrl + Alt + Space**, speak, let go: the text appears at your cursor. This first Windows release brings the features of the Mac app to Windows 10 (version 2004 or later) and Windows 11, 64-bit. Recognition and text optimisation run on your PC.

Download **AInautenVoice-win-Setup.exe** below. The installer is not signed yet, so Windows SmartScreen shows a warning. Compare the checksum with `SHA256SUMS.txt` if you like, then choose **More info** and **Run anyway**. Setup downloads the models once (3.4 GB). Without a graphics card, text optimisation took 4 to 11 seconds after a ten-second dictation on a four-core test machine. The **Original** style skips it.
