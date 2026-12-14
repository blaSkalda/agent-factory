# Agent Factory

Před prvním commitem v novém klonu [nainstaluj kontroly soukromí](dokumentace/soukromi.md).

Desktopová „továrna na agenty“. Zadáš úkol a repozitář a vybereš **výchozí nástroj** (třeba Claude Code
s Opus 5.5). Ten úkol rozdělí na **plány a sestaví z nich graf**: každému uzlu přidělí nástroj a model
podle toho, co umí, určí, co poběží souběžně, a kam dát review nebo **tvoje schválení**. Na uzel
v grafu klikneš a vidíš jeho plán, nástroj a model; všechno jde upravit. Pak flow spustíš. Nic se
necommituje, výsledek zůstane v pracovní složce ke kontrole.

## Uzly flow

| Uzel | Co dělá |
|---|---|
| Implementace | nástroj pracuje v repozitáři podle svého plánu; sezení si drží, aby mohl opravovat |
| Review | jiný nástroj nebo model zkontroluje změny z tohoto běhu jen pro čtení; připomínky vrátí implementaci k opravě |
| Analýza | nástroj jen pro čtení prostuduje existující kód podle plánu (audit, rešerše, porovnání, vyhodnocení jiných analýz) a napíše report, který dostanou další uzly i ty; nic nemění |
| Schválení | flow se zastaví a počká na tebe: schválíš, nebo napíšeš, co opravit. Bez implementace před sebou je to jen rozhodnutí: schválíš = pokračuje se, neschválíš = konec |
| Obrázky | vygeneruje obrázky (i ty, o které si implementace řekne sama); každý může mít až 6 předloh z repozitáře (postavy, kostýmy, styl, sousední panely), aby série držela pohromadě |

Uzly, které na sebe nečekají, běží současně. Když se návrh nepovede, „Základní flow“ postaví
implementaci výchozím nástrojem a review nástrojem jiného dodavatele, bez volání AI.

## Úlohy a historie

- **Úlohy:** vlevo nahoře v Továrně přepínáš mezi rozpracovanými úlohami. Každá má svůj repozitář, zadání a flow;
  „+ Nová úloha“ založí další. Najednou běží jedno flow.
- **Historie:** každý běh se uloží se zadáním, grafem, logem, diffem a předávkami. Běh jde otevřít v Továrně
  a spustit znovu.
- **Navázat na uzel:** implementačnímu uzlu z kteréhokoli běhu napíšeš další pokyn a on pokračuje ve své session
  nástroje, tedy si pamatuje, co dělal. Nic se nespouští znovu.
- **Úklid sessions:** sessions, které v Claude, agy a Codexu založila továrna, vidíš i s velikostí a můžeš je
  smazat. Tvoje vlastní sessions se tam neukazují.

## Pluginy

| Plugin | Umí | Modely | Platí se |
|---|---|---|---|
| Claude Code | implementace, review, návrh flow | Fable 5.2, Opus 5.5, Sonnet 5.5, Haiku 5.5 + aliasy | Claude Max (přihlášení) |
| Antigravity (Gemini) | implementace, review, návrh flow | seznam z `agy models` | Google AI Pro (přihlášení) |
| Codex (ChatGPT), experimentální | implementace, review, návrh flow, obrázky (vestavěný `image_gen`, bez API klíče) | katalog z `codex debug models` | předplatné ChatGPT (přihlášení) |
| Gemini obrázky | obrázky | 2 obrazové modely | API klíč, Cloud kredity z AI Pro |
| OpenAI obrázky | obrázky | `gpt-image-1` | API klíč, platí se zvlášť |

Připojení se dělá **v aplikaci**, záložka **Pluginy**: tlačítka Nainstalovat, Přihlásit, Zadat API klíč
a Ověřit. Instalace a přihlášení běží přímo v aplikaci (PowerShell na Windows, bash na
macOS/Linuxu), výstup je vidět na kartě. Při startu aplikace zkontroluje všechny pluginy; když některý
uzel flow nejde spustit, otevře rovnou Pluginy. Klíče se ukládají šifrovaně pro tvůj účet Windows.
Potřeba je jen git (a .NET 10 SDK pro spuštění ze zdrojáků).

## Aktualizace na pozadí

- **Nástroje** (Claude Code, Antigravity, Codex) se aktualizují samy jednou za 12 hodin, jen když neběží
  flow. Když nástroj odmítne model, protože je zastaralý (nové modely Claude potřebují nové CLI),
  aplikace ho aktualizuje a krok zopakuje.
- **Aplikace** nainstalovaná z MSI hlídá GitHub Releases tohohle repozitáře (přes tvoje přihlášené
  `gh`), novou verzi stáhne, ověří kontrolní součet a nainstaluje při zavření. V hlavičce se objeví
  „Nová verze · Restartovat“, pokud ji chceš hned.
- Obojí jde vypnout v Pluginech → Aktualizace. Novou verzi vydáš skriptem `installer/release.ps1`.

## Instalace

Instalátor (MSI, jen pro tvůj účet, bez práv správce, .NET na cílovém PC není potřeba):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File installer/build.ps1
```

Vytvoří `artifacts/AgentFactory-<verze>.msi` (nová verze nahradí starší). Vydání pro automatické
aktualizace (MSI jako GitHub release `v<verze>`):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File installer/release.ps1
```

 Po instalaci je aplikace v nabídce Start jako
„Agent Factory“; odinstaluje se přes Nastavení → Aplikace.

## Spuštění ze zdrojáků

```powershell
dotnet run --project src/AgentFactory.App
```

## Testy

```powershell
dotnet test
```

Podrobnosti o architektuře a rozhodnutích jsou v [CLAUDE.md](CLAUDE.md).
