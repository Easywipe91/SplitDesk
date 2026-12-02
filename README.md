# SplitDesk

Teilt einen Ultrawide-Monitor per Software in zwei Hälften – über **ein** Kabel, damit HDR, 240 Hz, VRR usw. erhalten bleiben.

- **Maximieren** füllt nur die Hälfte, auf der das Fenster liegt (nochmal maximieren = zurück)
- **Spiele** laufen randlos auf der linken Hälfte, die Taskleiste liegt dabei *hinter* dem Spiel
- Standard: **Original-Windows-Taskleiste**. Optional eigene **Taskleiste im Windows-11-Stil** nur auf einer Hälfte (Einstellungen):
  durchsichtig mit Acrylic-Unschärfe, angeheftete Apps (aus Windows + eigene, auch Store-Apps; Rechtsklick → Anheften/Lösen),
  Gruppierung pro Programm, Live-Vorschaubilder beim Drüberfahren, echte Tray-Symbole hinter dem Pfeil, Uhr
- Optional: Maus im Spiel auf dessen Hälfte festhalten (Tray-Menü, Standard aus)

## Bauen

**Variante A – GitHub (ohne lokale Installation):** Repo pushen → Actions → Lauf „build“ → Artefakt `SplitDesk` herunterladen.

**Variante B – lokal:** [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) installieren, dann:

```
dotnet publish SplitDesk/SplitDesk.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o out
```

Ergebnis: `out\SplitDesk.exe` (braucht die .NET 8 Desktop Runtime).

## Einrichtung

1. Monitor auf **ein Kabel** und normalen Modus (kein PBP) zurückstellen, 5120×1440.
2. Windows: *Einstellungen → System → Anzeige → Grafik → Standardgrafikeinstellungen* → **„Optimierungen für Spiele im Fenstermodus“** an (wichtig für HDR/VRR im randlosen Modus).
3. `SplitDesk.exe` starten – das Einstellungsfenster öffnet sich. Dort Autostart („im Hintergrund“), Aufteilung, Taskleiste und gespeicherte Spiele einstellen. Später: Doppelklick aufs Tray-Symbol (zwei Rechtecke) oder die .exe einfach nochmal starten.
4. Spiel starten, im Spiel **Fenstermodus/Randlos mit 2560×1440** wählen, dann **Strg+Alt+G** drücken → Spiel wird dauerhaft gemerkt.

## Fenster auf die Hälften legen

Jede Hälfte verhält sich wie ein eigener Monitor mit zwei Spalten:

- **Win+← / Win+→** – in die linke/rechte Spalte der Hälfte; nochmal → zurück bzw. weiter zur Nachbarhälfte (wie Windows mit zwei Monitoren)
- **Win+↑** – ganze Hälfte · **Win+↓** – ursprüngliche Größe bzw. minimieren · **Win+Shift+← / →** – auf die andere Hälfte
- **Ziehen an den oberen Rand** – Auswahl „ganze Hälfte / linke Spalte / rechte Spalte“, beim Loslassen rastet das Fenster dort ein
- **Snap Assist** – nach dem Einrasten in eine Spalte erscheinen die übrigen Fenster als Vorschau für die freie Spalte
- **Am linken/rechten Bildschirmrand ablegen** – landet passgenau auf der äußeren Hälfte
- **Programme fest zuweisen** – Einstellungen → „Programme“: z. B. Discord immer rechts (auch nach Neustart)
- **Layout wiederherstellen** – nach Standby oder Monitor-Aus wandern die Fenster zurück an ihren Platz

## Hotkeys

| Taste | Aktion |
|---|---|
| Win+← / → | Linke/rechte Spalte der Hälfte, weiter zur Nachbarhälfte |
| Win+↑ / ↓ | Ganze Hälfte / ursprüngliche Größe bzw. minimieren |
| Win+Shift+← / → | Auf die andere Hälfte |
| Strg+Alt+← / → | Aktives Fenster auf linke/rechte Hälfte |
| Strg+Alt+↑ | Auf Hälfte maximieren / zurück |
| Strg+Alt+↓ | Ursprüngliche Größe |
| Strg+Alt+G | Aktives Programm als Spiel an/aus |
| Strg+Alt+C | Maus im Spiel festhalten an/aus |
| Win+1 … 9 | App an Position 1–9 (eigene Taskleiste) |

## Updates

SplitDesk prüft 20 s nach dem Start und danach alle 6 Stunden auf eine neue Version (GitHub-Releases),
lädt sie, ersetzt sich selbst und startet neu – nie während ein Spiel läuft. Abschaltbar in den Einstellungen.
Die .exe sollte in einem Ordner liegen, in den sie schreiben darf (nicht unter „Programme“).

## Konfiguration

`%APPDATA%\SplitDesk\config.json` (Tray-Menü → „Konfiguration öffnen“, danach „neu laden“):

```json
{
  "SplitRatio": 0.5,
  "TaskbarSide": "Left",
  "GameSide": "Left",
  "TaskbarHeight": 48,
  "HideWindowsTaskbar": false,
  "InterceptMaximize": true,
  "ClipCursorInGames": false,
  "Games": [ "eldenring.exe" ],
  "IgnoreMaximize": [ ]
}
```

## Notfall

Falls SplitDesk abstürzt und die Taskleiste weg bleibt: `Win+R` → `SplitDesk.exe --restore` (oder Explorer im Task-Manager neu starten).

## Grenzen

- Spiele im **exklusiven** Vollbild belegen immer den ganzen Monitor – im Spiel randlos/Fenster wählen.
- Manche Spiele bieten HDR nur im exklusiven Vollbild an; das kann kein externes Tool ändern.
- Windows-eigenes Snap (Win+←/→) kennt die Taskleiste nicht – lieber Strg+Alt+Pfeile nutzen.

## Danksagung

Die Tray-Symbole der eigenen Taskleiste nutzen [ManagedShell](https://github.com/cairoshell/ManagedShell) (Cairo Shell), lizenziert unter Apache-2.0.
