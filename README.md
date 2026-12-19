# Guild Stash Manager

*by the **HelpersOfExile** guild · Path of Exile 2* · [Polski ⬇](#po-polsku)

See **who put what into the guild stash and who took what out** – without spreadsheets and without typing a single number.
Download the stash history CSV from the official Path of Exile site, drop it into the program, and get:

- a **history** of every deposit/withdrawal (search, filters, colour-coded) with *whose item was taken*,
- **member statistics**: units deposited, withdrawn, balance – per day, week, month or the whole league,
- **rankings** and a **per-player breakdown** ("what exactly did this player take?"),
- **alerts** with configurable thresholds – only *flags for manual review*, never accusations; mark them reviewed and add notes,
- **reports** (daily, weekly, player, tab, suspicious) as CSV and as text ready to paste into Discord – nothing is ever published automatically,
- an **end-of-day reminder** and automatic import of new CSV files from your Downloads folder,
- **Polish and English** interface, dark theme, one-click updates.

## Install

1. Download `GuildStash-v…-win-x64.zip` from the **Releases** page and unzip it anywhere (or just download `GuildStash.exe`).
2. Run `GuildStash.exe`. Nothing else to install – .NET and SQLite are inside. Windows 10/11, 64-bit.
3. Windows SmartScreen may say "unknown publisher" because the program is not code-signed: *More info → Run anyway*.

## First use (2 minutes)

1. **Settings → Guild ID**: paste the address of your guild page (`https://www.pathofexile.com/guild/profile/<ID>`) – the ID is extracted for you. (On the first start there is a box for this on the welcome screen.)
2. Click **Guild history (GGG site)**, sign in on the official site, pick a date range and press **Download CSV**.
3. Drag the file onto the program window (or press **Import CSV…**). Importing overlapping exports is safe – duplicates are skipped, genuinely identical operations are kept.
4. Optional but recommended: **Settings → Use the Downloads folder** – from then on new exports are imported automatically, and **⟳ Refresh** loads anything you downloaded while the program was closed. Turn on the **daily reminder** (and "start with Windows") to get nudged at the end of the day.

## What the program does *not* do

- **It cannot download the history by itself.** GGG offers no API for the guild stash history, and the only way to automate it would be to hand a session cookie or password to a third-party tool – which this program deliberately never asks for. The manual *Download CSV* step is the whole price of staying within GGG's rules.
- It does **not** call anyone a thief. "Took someone else's item" is normal in a guild; alerts only point at patterns worth a human look.
- Quantities come from the log: the log prints a count only for stacks (`20× Chaos Orb`), so entries without a count are counted as **1 piece**, and partial stack withdrawals show up as "stack change" with an unknown amount. Treat currency sums as a lower bound.

## Privacy

All data stays on your computer in `%APPDATA%\GuildStash` (database, settings, `crash.log`). The only network use is the optional once-a-day update check, which talks to `github.com` only and sends no data except a generic program name and version. Member account names are stored locally – handle exports and reports with the same care as your guild's other member data.

## Updates

**Settings → About and updates → Check for updates.** If a newer release is published, **Download and install** fetches the new `GuildStash.exe`, verifies it against the published SHA-256 checksum, replaces itself and restarts; your data is untouched. (The checksum protects against corrupt downloads; it is not a code signature – install only from the official releases page.) A "New version" button also appears in the header when an update is waiting.

## Build from source

```powershell
dotnet test tests\GuildStash.Tests
powershell -File tools\release.ps1      # tests + single-file EXE + SHA-256 + zip in .\release
```

.NET 8 SDK, Windows (WPF). `Core` (parsing, storage, analysis, reports, updater) has no UI dependencies and is covered by tests. To translate the program, add entries to `src\GuildStash.Core\Loc.En.cs` style tables (the Polish text is the key).

## Disclaimer

Not affiliated with, endorsed by or connected to Grinding Gear Games. *Path of Exile* is a trademark of Grinding Gear Games. MIT License – see `LICENSE`.

---

## Po polsku

**Guild Stash Manager** pokazuje, **kto co wrzucił do stasha gildii i kto co z niego wyciągnął** – bez arkuszy i ręcznego liczenia. Pobierasz CSV z historią stasha z oficjalnej strony Path of Exile, wrzucasz go do programu i dostajesz historię z podziałem na graczy, statystyki, rankingi, alerty do ręcznej weryfikacji oraz gotowe raporty na Discorda (nic nie jest publikowane automatycznie). Interfejs jest po polsku i angielsku, ciemny motyw, aktualizacje jednym kliknięciem.

**Instalacja:** pobierz `GuildStash-v…-win-x64.zip` ze strony *Releases*, rozpakuj i uruchom `GuildStash.exe` (nic więcej nie trzeba instalować). Windows może ostrzec o „nieznanym wydawcy” (program nie jest podpisany): *Więcej informacji → Uruchom mimo to*.

**Pierwsze użycie:** w *Ustawieniach* wklej adres strony gildii (ID wyciągnie się samo) → kliknij *Historia gildii (strona GGG)* → *Download CSV* → przeciągnij plik na okno programu. Polecam *Użyj folderu Pobrane* (automatyczny import), *⟳ Odśwież* oraz codzienne przypomnienie.

**Czego program nie robi:** nie pobiera historii sam – GGG nie ma do tego API, a jedyny automat wymagałby ciasteczka sesji lub hasła, o które program celowo nie prosi. Nie oskarża nikogo o kradzież – alerty to tylko flagi. Ilości pochodzą z logu (wpisy bez liczby to 1 szt.; częściowe wyciągnięcia ze stosu widać jako „zmiana stosu”).

**Prywatność:** dane zostają na Twoim komputerze (`%APPDATA%\GuildStash`). Jedyne połączenie to opcjonalne, codzienne sprawdzenie aktualizacji z `github.com` (bez wysyłania danych).

**Aktualizacje:** *Ustawienia → O programie i aktualizacje → Sprawdź aktualizacje*; nowa wersja jest pobierana, weryfikowana sumą SHA-256 i instalowana jednym kliknięciem.

Program nie jest powiązany z Grinding Gear Games. Licencja MIT.
