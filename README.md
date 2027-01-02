# Agent Factory

Desktopová „továrna na agenty“. Zadáš úkol a repozitář a vybereš **výchozí nástroj** (třeba Claude Code
s Opus 5.5). Ten úkol rozdělí na **plány a sestaví z nich graf**: každému uzlu přidělí nástroj a model
podle toho, co umí, určí, co poběží souběžně, a kam dát review nebo **tvoje schválení**. Na uzel
v grafu klikneš a vidíš jeho plán, nástroj a model; všechno jde upravit. Pak flow spustíš. Nic se
necommituje, výsledek zůstane v pracovní složce ke kontrole.

Staví se na předplatných (přihlášení v CLI nástrojích), ne na placených API, kde to jde.

## Stažení

Poslední vydání: [github.com/blaSkalda/agent-factory/releases/latest](https://github.com/blaSkalda/agent-factory/releases/latest)

- **Windows:** `AgentFactory-<verze>.msi`. Instaluje se jen pro tvůj účet, bez práv správce, .NET není potřeba.
  Aktualizuje se sama.
- **macOS:** `AgentFactory-<verze>-macos-arm64.dmg` (Apple Silicon) nebo `-macos-x64.dmg` (Intel).
- **Linux:** `AgentFactory-<verze>-linux-x64.AppImage` nebo `-linux-arm64.AppImage`. Jeden soubor pro každou
  distribuci s glibc: `chmod +x AgentFactory-*.AppImage` a spustit. Kde chybí FUSE (kontejner, WSL), přidej
  `--appimage-extract-and-run`.

Instalátory zatím **nejsou podepsané**. Windows a antivirus na to mohou upozornit; na Macu při prvním spuštění
povol aplikaci v Nastavení systému → Soukromí a zabezpečení → „Přesto otevřít“.

Implementační uzly spouštějí příkazy v repozitáři, na kterém pracují. **Pouštěj továrnu jen na repozitáře,
kterým věříš.**

## Jak vzniká flow

1. **Návrh.** Výchozí nástroj navrhne graf a k němu **upřesněné zadání** (cíl, rozsah, hotovo když, předpoklady).
   Vidíš svoje zadání i jeho upřesnění.
2. **Upřesnění v chatu.** Napíšeš plánovači, co změnit („přidej testy, review dej Codexu“), on upraví graf
   a vypíše, co změnil. „Zpět“ změnu vrátí.
3. **Ruční úpravy.** Uzly jde přidávat, kopírovat a mazat, šipky závislostí táhnout myší.
4. Když se návrh nepovede, „Základní flow“ postaví implementaci a review bez volání AI.

### Uzly

| Uzel | Co dělá |
|---|---|
| Implementace | nástroj pracuje v repozitáři podle svého plánu; sezení si drží, aby mohl opravovat |
| Review | jiný nástroj nebo model zkontroluje změny z tohoto běhu jen pro čtení. Když chce změny, flow se zastaví a rozhodneš ty: přijmout a pokračovat, nebo vrátit implementaci k opravě |
| Analýza | nástroj jen pro čtení prostuduje existující kód (audit, rešerše, porovnání) a napíše report pro další uzly i pro tebe; nic nemění |
| Schválení | flow počká na tebe: schválíš, nebo napíšeš, co opravit. Tvoje poznámka jde dalším uzlům |
| Obrázky | vygeneruje obrázky (i ty, o které si implementace řekne sama); každý může mít až 6 předloh z repozitáře |

Uzly, které na sebe nečekají, běží současně. Každý uzel začíná s čistou session a dostane **předávky**
(markdown) uzlů před sebou; opravy pokračují v session uzlu.

### Když flow čeká na tebe

- **Porada s modely:** u schválení nebo review se zeptáš všech připojených nástrojů najednou, každý odpoví
  a v dalším kole reagují na sebe. U každého zvolíš model a úsilí. Porada jde do předávky.
- **Vstoupit do session:** otevře session uzlu v jeho vlastním CLI v okně terminálu (Windows).

### Víc úloh zároveň a worktree

Úlohu jde přepnout i za běhu: běžící pokračuje na pozadí a u jména je vidět, jestli běží, čeká na tebe, nebo doběhla.
S přepínačem **Běžet ve worktree** dostane běh vlastní git worktree (složka `.agent-factory/worktrees` v repozitáři)
na vlastní větvi z posledního commitu, takže na jednom repozitáři může běžet víc úloh a hlavní složka zůstane, jak je.
Po běhu změny převezmeš tlačítkem **Převzít změny** jako necommitnuté změny; nic se necommituje. Ve worktree nejsou
necommitnuté změny hlavní složky ani soubory, které git ignoruje (`node_modules`, `.env`). Bez worktree smí v jedné
složce běžet jen jedna úloha.

### Postupně („mlha války“)

Druhý režim běhu: plánovač navrhne ideální cestu, podrobně naplánuje jen první krok a zbytek načrtne. Po každé
vrstvě zkontroluje, jestli výsledek odpovídá očekávání. Když ano, naplánuje další krok a jede dál. Když ne,
běh počká, ukáže odchylku a návrh, a další kroky doladíš v chatu.

## Průběh a výsledky

- **Průběh:** log po sessions, u uzlu s prohlížečem živý obraz stránky a její konzole (zvuk jde zapnout).
- **Diff:** změny po souborech, markdown vykreslený.
- **Obrázky:** všechno, co běh vytvořil, včetně screenshotů.
- **Spotřeba:** tokeny každého uzlu, u Clauda i stav 5hodinového a týdenního okna. Před spuštěním odhad
  podle historie běhů.
- Každý výstup jde označit a zkopírovat; Průběh má „Kopírovat log“.

## Úlohy a historie

- **Úlohy:** víc rozpracovaných úloh, každá se svým repozitářem, zadáním a flow. Jdou přejmenovat, duplikovat,
  smazat; flow jde exportovat do souboru a importovat jinam. Najednou běží jedno flow.
- **Historie:** každý běh se ukládá průběžně se zadáním, grafem, logem, diffem a předávkami.
- **Pokračovat od chyby / od stavu:** běh, který spadl, byl přerušen nebo narazil na limit, pokračuje tam, kde
  skončil; hotové uzly se přeskočí. Jednotlivý uzel jde spustit znovu.
- **Navázat na uzel:** implementačnímu uzlu z kteréhokoli běhu napíšeš další pokyn a pokračuje ve své session.
- **Navazující flow:** z výsledků běhu naplánuje další úlohu („Název v2“).
- **Úklid sessions:** sessions, které v nástrojích založila továrna, vidíš s velikostí a můžeš je smazat.

## Pluginy

| Plugin | Umí | Platí se |
|---|---|---|
| Claude Code | implementace, review, analýza, návrh flow | Claude Max (přihlášení) |
| Antigravity (Gemini) | implementace, review, analýza, návrh flow, obrázky | Google AI Pro (přihlášení) |
| Codex (ChatGPT), experimentální | implementace, review, analýza, návrh flow, obrázky | předplatné ChatGPT (přihlášení) |
| Grok (xAI), experimentální | implementace, review, analýza, návrh flow | předplatné xAI nebo `XAI_API_KEY` |
| Gemini obrázky | obrázky | API klíč |
| OpenAI obrázky | obrázky | API klíč, platí se zvlášť |

Připojení se dělá **v aplikaci**, záložka **Pluginy**: Nainstalovat, Přihlásit, Zadat API klíč, Ověřit,
Odhlásit a vypínač pluginu. Instalace a přihlášení běží přímo v aplikaci, výstup je vidět na kartě.
Klíče se na Windows ukládají šifrovaně pro tvůj účet. Potřeba je git.

Tamtéž:

- **Limity předplatných:** když je okno nástroje nad prahem (výchozí 90 %), uzel počká na reset a pokračuje sám.
- **Vzdálené ovládání:** sledování běhu a schvalování z telefonu přes QR kód (Tailscale, nebo domácí síť).
- **Aktualizace:** nástroje se aktualizují samy jednou za 12 hodin, když neběží flow. Aplikace z MSI hlídá
  vydání tohoto repozitáře (přes tvoje přihlášené `gh`), novou verzi stáhne, ověří kontrolní součet
  a nainstaluje při zavření. Obojí jde vypnout.

Na macOS a Linuxu zatím chybí: aktualizace aplikace, ukládání API klíčů (berou se z prostředí), „Vstoupit do
session“ a instalace Claude Code a Antigravity z aplikace.

## Vývoj

Potřebuješ .NET 10 SDK a git.

```powershell
dotnet run --project src/AgentFactory.App
```

```powershell
dotnet test
```

Analýza kódu (.NET analyzers a SonarAnalyzer) je součást buildu; nový nález build shodí.

### Soukromí před prvním commitem

Repozitář je veřejný. V novém klonu nejdřív nainstaluj kontroly soukromí
([dokumentace/soukromi.md](dokumentace/soukromi.md)):

```powershell
python -I tools/privacy.py install
```

Hooky pak před každým commitem a pushem kontrolují e-maily, klíče, soukromé cesty a historii. Na GitHubu totéž
dělá workflow `Privacy`, který je na `master` povinný. Na `master` se dá dostat jen přes pull request:
větev → PR → kontrola `privacy` projde → squash nebo rebase merge.

### Instalátor a vydání

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File installer/build.ps1
```

Vytvoří `artifacts/AgentFactory-<verze>.msi`. Verze je v `src/AgentFactory.App/AgentFactory.App.csproj`.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File installer/release.ps1
```

Vydá MSI jako GitHub release `v<verze>` (nepodepsané jen s `-AllowUnsigned`). Vydání spustí workflow, který
postaví a přiloží oba DMG pro macOS, a druhý, který postaví a přiloží oba AppImage pro Linux.

Architektura a důvody rozhodnutí jsou v [CLAUDE.md](CLAUDE.md), stav a rozhodnutí v [dokumentace/](dokumentace/).
