# SplitDesk

🇬🇧 [English](README.md) · 🇩🇪 Deutsch

**Teilt einen Ultrawide-Monitor per Software in zwei Hälften – als wären es zwei Monitore.**

Viele Ultrawide-Monitore können sich per Bild-in-Bild (PBP) in zwei Bildschirme aufteilen, verlieren dabei aber
oft wichtige Funktionen wie HDR, hohe Bildwiederholraten oder VRR (FreeSync/G-Sync). SplitDesk macht die Aufteilung
stattdessen in Windows: Der Monitor läuft weiter über **ein Kabel** mit allen Funktionen, die er normalerweise hat –
und Fenster, Spiele und Taskleiste verhalten sich trotzdem wie auf zwei getrennten Bildschirmen.

Funktioniert mit jedem breiten Monitor (z. B. 21:9 oder 32:9), die Aufteilung ist frei einstellbar.

## Funktionen

**Fenster**
- **Maximieren** füllt nur die Hälfte, auf der das Fenster liegt
- Jede Hälfte hat **zwei Spalten** – Fenster rasten wie bei Windows nebeneinander ein
- **Win+Pfeiltasten** wie bei zwei Monitoren, **Einrasten beim Ziehen** an den Rändern und oben (mit Auswahl ganze Hälfte / Spalte)
- **Snap Assist**: nach dem Einrasten in eine Spalte werden die übrigen Fenster für die freie Spalte angeboten
- **Vollbild** (z. B. YouTube) bleibt auf der eigenen Hälfte und nutzt die volle Höhe (Taskleiste dort auf Wunsch sichtbar); ist die andere leer, wird sie schwarz
- **Programme merken sich ihren Platz**: ein Fenster öffnet sich dort, wo es zuletzt angedockt war
- **Programme fest zuweisen**: z. B. Discord öffnet sich immer rechts (auch in einer Spalte) – auch nach einem Neustart
- **Szenen**: ganze Fensteranordnungen speichern und mit einem Tastendruck wiederherstellen – fehlende Programme werden gestartet
- **Layout wiederherstellen** nach Standby oder wenn der Monitor aus- und wieder angeht
- **Maus-Akku im Tray** (wahlweise): Akkustand kabelloser Razer-Mäuse als Symbol oder mit Zahl – die Naga Pro wird direkt gefragt, andere Mäuse brauchen Razer Synapse 4

**Spiele**
- Gespeicherte Spiele laufen **randlos auf einer Hälfte** – oder auf Wunsch einzeln über den **ganzen Monitor**
- Taskleiste geht dabei hinter das Spiel, Maus optional auf der Spielhälfte festhalten

**Taskleiste (optional)**
- Eigene **Taskleiste im Windows-11-Stil** auf beiden Hälften (oder nur einer): durchsichtig, angeheftete Apps,
  Gruppierung, Vorschaubilder (mit großer Vorschau und Musiktasten), Dateien über ein Symbol in ein Fenster ziehen, Tray-Symbole hinter dem Pfeil, Uhr, Kontextmenüs, Symbole per Drag & Drop sortieren
- **Sprunglisten** im Rechtsklick-Menü: Aufgaben und zuletzt verwendete Dateien eines Programms, beim Explorer die angehefteten Ordner
- Eigenes **Startmenü** (klassischer Stil: angeheftete Apps, alle Programme, Suche, Ordner, Ausschalten) – öffnet über dem angeklickten Startknopf, auch per Win-Taste
- Eigenes **Lautstärke**-Fenster mit Medien-Steuerung, Lautstärke pro App, Netzwerk-Status und Ausgabegerät; **Kalender** mit Mitteilungen – direkt über der angeklickten Leiste
- Alternativ bleibt die normale Windows-Taskleiste

**Sonstiges**
- Einstellungsfenster mit allen Optionen, Autostart im Hintergrund
- **Automatische Updates** mit „Was ist neu“-Anzeige, Prüfsumme und automatischem Rückfall, falls eine neue Version nicht stabil läuft
- **Absturzwächter**: stellt nach einem Fehler Taskleiste und Windows-Andocken wieder her und startet SplitDesk neu
- Einstellungen **sichern und laden**, **Fehlerbericht** als ZIP per Klick

## Installation

1. Unter [Releases](../../releases/latest) **`SplitDesk-Setup.exe`** herunterladen und starten (keine Admin-Rechte nötig).
2. Falls nötig die [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) installieren – der Installer weist darauf hin.
3. Fertig: Eintrag im Startmenü, Autostart (abwählbar), Deinstallation über *Einstellungen → Apps* setzt Taskleiste und Windows-Andocken zurück.

Ohne Installation: `SplitDesk.exe` in einen Ordner legen, in den sie schreiben darf (z. B. `C:\Tools\SplitDesk`, **nicht** unter „Programme“) – sonst funktionieren die automatischen Updates nicht.

Später öffnest du die Einstellungen per Doppelklick aufs Tray-Symbol oder indem du die .exe nochmal startest.

**Empfohlen:**
- Monitor im normalen Modus betreiben (kein PBP/PIP), volle native Auflösung.
- *Windows-Einstellungen → System → Anzeige → Grafik → Standardgrafikeinstellungen* → **„Optimierungen für Spiele im Fenstermodus“** einschalten (wichtig für HDR und VRR bei randlosen Spielen).

## Spiele einrichten

1. Spiel starten und im Spiel **„Randlos“ bzw. „Fenstermodus“** wählen – mit der Auflösung einer Monitorhälfte
   (z. B. 2560×1440 bei einem 5120×1440-Monitor).
2. **Strg+Alt+G** drücken – das Spiel wird gespeichert und läuft ab jetzt immer auf seiner Hälfte.
3. Soll ein Spiel den ganzen Monitor nutzen: *Einstellungen → Spiele* → Spiel auswählen → „über den ganzen Monitor“.

## Szenen und Stream Deck

1. Fenster so anordnen, wie du sie brauchst, dann *Einstellungen → Szenen → „Anordnung speichern …“* (oder Rechtsklick auf das Tray-Symbol → *Szenen*).
2. Aufrufen: im Tray-Menü, per Tastenkürzel (**Strg+Alt+F1 … F9**, unter „Kürzel“ wählbar) oder mit dem Stream Deck.

SplitDesk startet Programme der Szene, die noch nicht laufen, legt alles an seinen Platz und minimiert auf Wunsch den Rest.

**Stream Deck:** *Einstellungen → Szenen → „Stream-Deck-Plugin installieren“*, Stream Deck einmal neu starten, dann
„SplitDesk → Szene“ auf eine Taste ziehen und die Szene auswählen. Die Taste zeigt die Anordnung, die aktive Szene und den Fortschritt.
Das Plugin hält sich mit SplitDesk selbst aktuell.

**Aus anderen Programmen** (z. B. Streamer.bot): `SplitDesk.exe --scene "Streamen"`, speichern mit `--save-scene "Streamen"`.

Programme werden ohne Parameter gestartet. Liegt OBS schon im Infobereich, holt SplitDesk es von dort nicht zurück, sondern meldet das.

## Tastenkürzel

| Taste | Aktion |
|---|---|
| Win+← / → | Linke/rechte Spalte der Hälfte, weiter zur Nachbarhälfte bzw. zurück |
| Win+↑ / ↓ | Ganze Hälfte / ursprüngliche Größe bzw. minimieren |
| Win+Shift+← / → | Auf die andere Hälfte |
| Strg+Alt+← / → | Aktives Fenster auf die linke/rechte Hälfte |
| Strg+Alt+↑ / ↓ | Auf der Hälfte maximieren / ursprüngliche Größe |
| Strg+Alt+G | Aktives Programm als Spiel speichern / entfernen |
| Strg+Alt+C | Maus im Spiel festhalten an/aus |
| Strg+Alt+F1 … F9 | Szene aufrufen (vorher in den Einstellungen zuweisen) |
| Win+1 … 9 | App an Position 1–9 (eigene Taskleiste) |

**Ziehen mit der Maus:** oben am Rand = Auswahl ganze Hälfte / linke / rechte Spalte ·
linker bzw. rechter Bildschirmrand = äußere Spalte · kurz auf der Trennlinie verweilen = innere Spalte.
Solange SplitDesk läuft, ist das Andocken von Windows selbst ausgeschaltet (wird beim Beenden wiederhergestellt).

## Gut zu wissen

- **Exklusives Vollbild** belegt in Windows immer den ganzen Monitor – Spiele deshalb auf „Randlos“ stellen.
- Manche Spiele bieten HDR nur im exklusiven Vollbild an; das kann kein externes Programm ändern.
- **Firefox:** Damit Video-Vollbild auf der Hälfte bleibt, in `about:config` den Wert
  `full-screen-api.ignore-widgets` auf `true` setzen. Chrome, Edge & Co. brauchen das nicht.
- Programme, die sich gegen das Vollbild auf der Hälfte wehren (z. B. Edge), bekommen automatisch die volle Höhe.
- Schnelleinstellungen (Win+A) und das Windows-Mitteilungscenter öffnen weiterhin dort, wo Windows sie hinlegt.

## Notfall

Normalerweise erledigt das der Absturzwächter automatisch. Falls trotzdem die Taskleiste oder das Windows-Andocken fehlt:
`Win+R` → Pfad zur `SplitDesk.exe` gefolgt von ` --restore` (oder Explorer im Task-Manager neu starten).

Einstellungen und Protokoll liegen unter `%APPDATA%\SplitDesk` (`config.json`, `log.txt`).

## Selbst bauen

[.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) installieren, dann:

```
dotnet publish streamdeck/SplitDeskDeck.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o out-deck
dotnet publish SplitDesk/SplitDesk.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o out
```

Ergebnis: `out\SplitDesk.exe`. Jeder Push auf `main` baut außerdem automatisch über GitHub Actions und veröffentlicht ein Release.

## Danksagung

Die Tray-Symbole der eigenen Taskleiste nutzen [ManagedShell](https://github.com/cairoshell/ManagedShell) (Cairo Shell), lizenziert unter Apache-2.0.
