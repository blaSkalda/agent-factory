# Reporty

Recenze, audity a měření: co se zjistilo, verdikt po bodech, co z toho plyne.
Nejnovější nahoře. Otevřené body se přepisují i do `stav.md`, ne jen sem.

## 2027-01-01 — víc úloh zároveň a worktree pro běh

Měřeno na větvi `feat/worktrees-parallel-tasks`; vydáno v 0.0.49 dne 2027-01-02.

- **Testy:** 401 prošlo (7 nových nad skutečným gitem: vytvoření worktree z HEAD; převzetí úprav, nových, smazaných,
  binárních a CRLF souborů i commitu agenta bez dotčení indexů; nic k převzetí; konflikt přes 3-way nechá značky;
  smazání složky i větve; cizí záznam odmítnut; repozitář bez commitu odmítnut). Sestavení 0 varování.
- **Přepínání úloh, headless (15 kontrol, všechny prošly):** úloha A „běží“ → Nová úloha se otevře vedle, okno ukazuje
  ji, A si drží svou; přepnutí zpět na A vrátí její pracovní plochu a nečinná B se uloží a zahodí; čekající schválení
  A je vidět v přepínači („čeká na tebe“) a ve stavovém řádku B; přepnutí v klidu načte úlohu na místě jako dřív.
  Nalezená a opravená chyba: přepnutí v klidu hledalo držitele úlohy až po změně výběru, takže našlo samo sebe.
- **Naostro, scratch repozitář, Claude Code (haiku):** dvě úlohy spuštěné 3 s po sobě běžely zároveň, každá ve svém
  worktree; `a.txt` jen v prvním, `b.txt` jen v druhém, hlavní složka beze změny; Převzít změny přineslo `b.txt` jako
  necommitnutou změnu, Smazat worktree odstranilo složku i větev; po přepnutí na A její výsledek a diff. Uzel stál
  123 k tokenů (ekvivalent 0,01 USD).
- **Neověřeno:** běh s více uzly a schválením ve worktree, pokračování přerušeného běhu ve worktree, převzetí
  s konfliktem z aplikace (jen testem jádra), vzdálené ovládání při dvou běžících úlohách, skutečné okno (jen headless).

## 2026-12-14 — rozbitá čeština v poznámkách k vydání

- Na pokyn majitele („Ano, oprav“): poznámky vydání v0.0.41–v0.0.45 v soukromém repozitáři měly místo češtiny
  mojibake (`NainstalovanÃ©`). Příčina: Windows PowerShell 5.1 čte skript bez BOM v kódové stránce ANSI a nativnímu
  programu předává argumenty v kódové stránce konzole. Oprava: `release.ps1` a `build.ps1` uložené jako UTF-8 s BOM,
  poznámky jdou do `gh` přes UTF-8 soubor (`--notes-file`). Ověřeno v PS 5.1: skript se načte se správným „é“ a „ř“,
  zápis a čtení souboru beze ztráty; skutečné vydání s novým skriptem zatím neproběhlo. Veřejné v0.0.45 má poznámky
  v pořádku. Pak („Oprav i poznámky starých vydání v privátním repu“): rozbité byly v0.0.39–v0.0.45 (ze 42 vydání),
  přepsané přes `gh release edit --notes-file`, čteno zpět. ✅

## 2026-12-28 — AppImage pro Linux

- Majitel: „zjistil jsem ze nemame image pro linux“; vybral AppImage pro x64 i arm64. Přidáno `installer/linux/`
  (`build.sh`, `AppRun`, `agent-factory.desktop`) a workflow `linux.yml` podle macOS (kontrola soukromí historie
  i obsahu, start aplikace pod Xvfb, přiložení k vydání). V aplikaci: PATH z přihlašovacího shellu i na Linuxu, text
  u aktualizací.
- Lokálně ve WSL Ubuntu 22.04 skutečným `build.sh` (publish pro `linux-x64` z Windows, WSL nemá SDK): 58 MB; přes FUSE
  běžela po 25 s, s `--appimage-extract-and-run` po 15 s, 171 MB RSS. Holé WSL nemá `libICE`/`libSM` (pro test z apt),
  bez nich aplikace spadne při startu. Kontrola soukromí nad sestavením prošla, 394/394 testů.
- Na GitHubu (PR č. 3) se sestavily obě architektury (x64 57 MB, arm64 54 MB) a aplikace v obou běžela po 20 s pod
  Xvfb. Vydáno v 0.0.48 (2027-01-01).

## 2026-12-14 — markdown jde zkopírovat celý

- Majitel na odpovědi porady: „Tady se nedá kopírovat celý output“. Výběr myší končil na hranici odstavce. `MarkdownView`
  má tlačítko kopírování (vpravo nahoře při najetí myší) a nabídka má „Kopírovat celý text“; platí všude, kde se
  markdown vykresluje (porada, předávky, upřesněné zadání, odchylka, Diff). Headless: tlačítko se při najetí ukáže,
  schránka = celý zdroj markdownu, nabídka mimo markdown beze změny. Build bez varování, 394/394 testů. Vydáno v 0.0.47.

## 2026-12-14 — master jen přes pull request

- Na pokyn majitele („nastav na tomto repu aby se muselo jít jen přes PR“): ruleset `master` má navíc pravidlo
  `pull_request` (0 schválení, jen squash a rebase). Přímý push na master i fast-forward jsou odmítnuté. Tento záznam
  je první změna poslaná přes PR. ✅

## 2026-12-14 — README podle současného stavu

- Na pokyn majitele („Zkontroluj aktuálnost readme a dej to tam“): README popisovalo stav z listopadu. Doplněno:
  odkaz na stažení (MSI, DMG, nepodepsané), upřesněné zadání a chat s plánovačem, review bez automatických kol,
  porada s modely, postupný režim, Průběh/Diff/Obrázky/spotřeba, kopírování výstupů, úlohy a pokračování běhů,
  Grok a obrázky přes Antigravity, limity, vzdálené ovládání, co chybí na macOS, kontroly soukromí a postup na
  master. Bez osobních údajů. ✅

## 2026-12-14 — kontroly soukromí na veřejném repu a nastavení GitHubu

- Kontroly soukromí od ChatGPT (na pokyn majitele) doplněny na veřejný master (`03dbe30`): předchozí commit `2af8d6e`
  omylem přibalil jejich rozpracované úpravy sledovaných souborů bez nových souborů, takže `release.ps1` a macOS
  workflow volaly chybějící `tools/privacy.py`. Workflow `Privacy` na GitHubu prošel (207 vstupů, 7 testů OK);
  `privacy.py all` nad čistým klonem veřejného repa prošel, autoři jen noreply, převytvořit repo potřeba nebylo.
- Nastavení GitHubu (majitel, cíl pravidla upravil Claude na jeho pokyn „Udělej to ty!“), ověřeno přes API a stránku
  Emails v Chrome: e-mail skrytý a pushe s ním blokované; Secret scanning a Push protection zapnuté; ruleset
  `master` jen na výchozí větvi (původně omylem na všech větvích), bez výjimek, zákaz mazání a force push, povinná
  kontrola `privacy`. Na pokyn majitele („Udělej to“) přidán ruleset `tags`: existující tag nejde smazat ani přesunout;
  obsah nového tagu GitHub zkontrolovat neumí, tam chrání jen lokální hook. Tento záznam je první změna, která šla novou cestou (větev → `privacy` → fast-forward). ✅

## 2026-12-14 — kontrola veřejného repa, převytvořeno

- Na pokyn majitele („mrkni co jsme udělali a pokud je potřeba převytvoř veřejné repo“). Nález: commit `a18bb68` se
  soukromým e-mailem byl i po přepsání masteru dosažitelný přes `refs/pull/2/head` (jeho rodič), a ty GitHub nemaže.
  Strom ani ostatní commity e-mail neobsahovaly; seznam událostí repa e-mail neukazoval. Postup: zálohována aktiva obou
  vydání (6 souborů, sha256 shodné s digesty), staré repo → soukromé `agent-factory-public-old`, nové veřejné
  `agent-factory` s masterem `d9472e6` a tagy na `62bc0bd` / `4a2b779`, vydání v0.0.45 a v0.0.46 znovu s původními
  soubory a poznámkami. Ověřeno: `a18bb68` v novém repu neexistuje (422), všechny commity jen noreply, MSI se stahuje
  (200), staré repo zvenku 404. Ztraceno ve veřejném: PR #1 a #2 (jsou ve starém soukromém) a nastavení repa. ✅

## 2026-12-14 — vydání 0.0.46

- Na pokyn majitele („Vydej 0.0.46“): všechny výstupy jdou označit a zkopírovat (PR #2), první vydání z veřejného
  repozitáře s opraveným `release.ps1`: poznámky k vydání tentokrát s čistou češtinou, oprava tím ověřená naostro.
  Nepodepsané (`-AllowUnsigned`). sha256 MSI (`40d4f177…`) shodné s digestem na GitHubu. Workflow `macOS installer`
  doběhl za 6,5 min (arm64 hned, x64 čekal na runner ~3 min); přiloženy `-macos-arm64.dmg` (68 MB) a `-macos-x64.dmg`
  (70 MB). ✅

## 2026-12-14 — e-mail majitele v merge commitu, master přepsán

- Při slučování PR #2 se ukázalo, že merge commit PR #1 (sloučený tlačítkem na GitHubu) měl jako autora soukromý e-mail
  majitele, na veřejném masteru. `gh pr merge --author-email` s noreply adresou GitHub odmítl, PR #2 proto šel
  fast-forwardem. Na pokyn majitele („Ano, přepiš master“) master přepsán bez toho merge commitu (stejné soubory,
  force push); od teď se ve veřejném repu slučuje jen fast-forwardem (CLAUDE.md → „Public repository“). Staré SHA může
  na GitHubu zůstat dohledatelné, dokud ho nesmaže podpora; nastavení soukromí e-mailu je na majiteli. ✅

## 2026-12-14 — všechny výstupy jdou kopírovat

- Na pokyn majitele („potrebujeme aby se vsechny vystupy daly kopirovat“): 50 výstupních textů v hlavním okně
  (stavový řádek, předpověď spotřeby, odchylka a chat s plánovačem, inspektor uzlu, porada, Průběh, Historie, Pluginy,
  limity, vzdálené ovládání) je `SelectableTextBlock`, stejně jako potvrzovací dialog; české menu na pravém tlačítku
  (`Controls/CopyMenu.cs`: „Kopírovat vše“ / „Kopírovat výběr“, „Vybrat vše“), Průběh má „Kopírovat log“ a konzole
  prohlížeče tlačítko pro celou konzoli. Ověřeno headless: výběr + kopie, obě položky menu i „Kopírovat log“ naplnily
  schránku, styly tříd (`hint`, `mono`…) platí i pro vybíratelný text. 394/394 testů. Mimo: popisky v seznamech, kde
  klik vybírá položku (sessions, úlohy, běhy, výběry modelů), a texty uvnitř tlačítek. ✅

## 2026-12-10 — vydání 0.0.45

- Na pokyn majitele („Ano, vydej 0.0.45“): instalátor pro macOS (PR #77). Nepodepsané (`-AllowUnsigned`, na Macu jen
  ad-hoc podpis). sha256 MSI (`7fe40d3d…`) shodné s lokálním. Vydání spustilo workflow `macOS installer`: runner
  naskočil ~5 min po vydání, oba joby ~1,5 min, smoke test arm64 prošel; přiloženy `AgentFactory-0.0.45-macos-arm64.dmg`
  (68 MB) a `-x64.dmg` (70 MB). Ručně na Macu zatím nikdo neklikal. ✅

## 2026-12-10 — vydání 0.0.44

- Na pokyn majitele („Ano, vydej 0.0.44“): postupný běh („mlha války“): ideální cesta, bez opakování, kontrola
  plánovačem po každé vrstvě, při odchylce pauza a chat (PR #75). Nepodepsané (`-AllowUnsigned`). 0 varování, testy
  392/392. sha256 přílohy (`0fa8f69f…`) shodné s lokálním MSI. Naostro jen přes harness na scratch repozitáři
  (Claude Code); v nainstalované aplikaci zatím neklikáno. ✅

## 2026-11-29 — vydání 0.0.43

- Na pokyn majitele („Ano, vydej 0.0.43“): pole pro zprávy v poradě s modely a v chatu s plánovačem (vyšší, čitelná
  nápověda, Ctrl+Enter odešle; PR #73). Nepodepsané (`-AllowUnsigned`). 0 varování, testy 384/384. sha256 přílohy
  (`f2de142e…`) shodné s lokálním MSI. Porada s modely při čekajícím schválení nevykreslena. ✅

## 2026-11-26 — vydání 0.0.42

- Na pokyn majitele („Ano, vydej 0.0.42“): upřesněné zadání od plánovače a chat s plánovačem na jeho upřesnění
  (PR #71). Nepodepsané (`-AllowUnsigned`). 0 varování, testy 384/384 (třikrát po sobě). sha256 přílohy
  (`98c8472a…`) shodné s lokálním MSI. Naostro na scratch repozitáři Claude Code (návrh a upřesnění) a Codex (návrh);
  v nainstalované aplikaci zatím neklikáno. ✅

## 2026-11-26 — vydání 0.0.41

- Na pokyn majitele („Ano, vydej 0.0.41“): odhad spotřeby uzlů a flow, měření okna před uzlem a po něm (PR #69).
  Nepodepsané (`-AllowUnsigned`). 0 varování, testy 378/378. sha256 přílohy (`e1825136…`) shodné s lokálním MSI.
  Před vydáním nalezen a opraven nestabilní test: `FakeGate` bral rozhodnutí z nezamčené fronty, dvě souběžná review
  jednou za ~50 běhů dostala null (aplikace se ptá postupně, chyba byla jen v testu; po opravě 150/150). ✅

## 2026-11-24 — vydání 0.0.40

- Na pokyn majitele („Ano, vydej 0.0.40“): v poradě s modely výběr nástrojů, modelu a effortu u každého poradce
  (PR #67). Nepodepsané (`-AllowUnsigned`). 0 varování, testy 372/372. sha256 přílohy (`32135836…`) shodné
  s lokálním MSI. Naostro všechny čtyři nástroje s effortem `low`; porada z telefonu výběr zatím nemá. ✅

## 2026-11-24 — vydání 0.0.39

- Na pokyn majitele („Ano, vydej 0.0.39“): diff běhu po každém uzlu, takže Obrázky vidí obrázky všech agentů už
  během běhu, a dopočet diffu u přerušeného běhu (PR #65). Nepodepsané (`-AllowUnsigned`). 0 varování, testy 365/365.
  sha256 přílohy (`abfc2163…`) shodné s lokálním MSI. Průběžné obnovování ve skutečném flow zatím neviděno. ✅

## 2026-11-23 — vydání 0.0.38

- Na pokyn majitele („Ano, vydej 0.0.38“): plugin Grok, odhlášení a vypnutí u každého pluginu, worktree v plánu
  (PR #63). Nepodepsané (`-AllowUnsigned`). 0 varování, testy 363/363. sha256 přílohy (`7aa26336…`) shodné
  s lokálním MSI. Žádné odhlášení nespuštěno naostro; celý flow s Grokem v aplikaci zatím ne. ✅

## 2026-11-23 — vydání 0.0.37

- Na pokyn majitele („Ano, vydej 0.0.37“): opravy z code review od agy (PR #61). Nepodepsané (`-AllowUnsigned`).
  0 varování, testy 353/353. Nové kontroly `release.ps1` (čistý strom, HEAD = origin/master) prošly při tomto vydání.
  sha256 přílohy (`db27acd5…`) shodné s lokálním MSI. V okně neproklikané. ✅

## 2026-11-22 — code review od agy (0.0.36), vyhodnocení

Majitel: „Vyhodnoť code review od agy a udělej vše, co není nesmysl.“ Zdroj: `agy-code-review.md` v kořeni repozitáře
(necommitnutý, jako `security-reports/`), 73 nálezů (1 Critical, 16 High, 37 Medium, 19 Low) a návrhy architektury. Každý
nález ověřen proti kódu; ✅ opraveno, ◐ opraveno zčásti (zbytek s důvodem), ⏸️ platí, odloženo, ❌ neplatí / nesmysl.
Testy 334 → 353 (19 nových v `AgyReviewFixTests`), 0 varování.

**Critical a High**
- ✅ C-1 „Celý běh“ nedostával živý log a kopie logu rostla bez limitu: přidávání pro StepId null, odebírání při ořezu.
  Ověřeno i proti `RunSessionsViewModel` v testovacím programu.
- ✅ H-1 kola oprav se nepočítala do spotřeby nikam (CLAUDE.md tvrdil, že k review); nově k opravujícímu uzlu.
- ✅ H-2 id uzlu s diakritikou prošlo validací a spadlo za běhu: `FlowValidator.Slug` bez diakritiky, ASCII, max 64.
- ✅ H-3 uzel čekající na reset limitu ignoroval selhání sourozence: končí jako přeskočený.
- ✅ H-4 navázaný běh s implementátorem bez uložené session spadl v review: oprava pak běží v nové session.
- ✅ H-5 `StoreFiles.WriteAtomic`: vlastní dočasný soubor, opakování, úklid; čtení sdílené pro zápis.
- ✅ H-6 `OpenSessions`: registrace před startem, uvolnění při neúspěšném startu. (Souběh dvou `Open` neplatí: volá jen UI vlákno.)
- ✅ H-7 výjimka z obsluhy řádku zastavila čtení roury (hrozil zaseknutý nástroj): řádek se přeskočí, čte se dál.
- ✅ H-8 parsery Claude / Codex / agy padaly na pole jiného druhu (`"item": null`): řádek přeskočen.
- ◐ H-9 stará JS instalace Claude Code přes npm (`claude.cmd` → node) by odmítla schéma review; u majitele `claude.cmd`
  vede na `claude.exe`, které továrna volá přímo (ověřeno). Jen srozumitelnější hláška s radou nainstalovat nativně.
- ✅ H-10 soubor s požadavky na obrázky: odkaz mimo repozitář se nečte ani nemaže, limit 1 MB.
- ✅ H-11 aktualizace: podepsaná aplikace nainstaluje jen MSI se stejným vydavatelem (`Authenticode.PublisherOf`);
  dokud podepsaná není, rozhoduje digest jako dosud. Tím se samo zapne, až majitel podepíše (C-02).
- ✅ H-12 zrušení během startu prohlížeče nechalo Chrome a profil: úklid i při zrušení.
- ✅ H-13 únik `CdpWatcher` při rychlém přepínání uzlů, `HttpClient` uvolněný pod rozběhnutým připojením.
- ◐ H-14 `PluginViewModel` NRE po zavření okna a `ObjectDisposedException` u semaforů opraveny; `CancellationToken.None`
  u aktualizace nástrojů je **záměr** (CLAUDE.md „Updates“: zavření okna nesmí utnout `npm install -g`), neměněno.
- ✅ H-15 vzdálené ovládání: klíč relace v paměti, kde ho nejde uložit; starý QR obrázek uvolněn; neočekávaná chyba
  při startu serveru jako stavová hláška.
- ✅ H-16 `settings.json` atomicky (poškozený se odloží jako `.corrupt`); `BrowsersEnded` v každém výsledku běhu; širší
  zachycení chyb běhu.

**Medium**
- ✅ M-1 vydavatel podpisu přesně z atributu O certifikátu (ne podřetězec subjektu); ověřeno na skutečných `claude.exe` a
  `agy.exe`. ✅ M-2 uvolnění řetězce ve struktuře WinVerifyTrust, certifikát v `using`. ✅ M-3 `IsLink` pozná i odkaz bez
  cíle. ✅ M-4 cesty od agentů: dvojtečka (ADS), segment s mezerou/tečkou na konci, `.git` kdekoli v cestě.
  ✅ M-5 tag vydání jen `v1.2.3`. ✅ M-6 instalátor Claude s očištěným prostředím. ◐ M-7 limit velikosti stažení 1 GB;
  přesměrování mimo Google neplatí (sdílený `HttpClient` má `AllowAutoRedirect = false`). ✅ M-8 krátké kontroly
  nástrojů v soukromé složce místo `%TEMP%` (podstatné mimo Windows). ✅ M-9 typografické apostrofy v PowerShellu.
  ✅ M-10 importovaný PFX se smaže i po chybě sestavení. ✅ M-11 neplatný podpis (ne „nepodepsáno“) zastaví build i vydání.
- ✅ M-12 `CloseOutputAsync` místo `CloseAsync`, uvolnění ve `finally` (BrowserSound, CdpWatcher). ✅ M-13 jeden start
  prohlížeče naráz, havarovaný se uklidí, start po konci běhu se zastaví. ✅ M-14 zámek zápisu rozšíření.
  ✅ M-15 odpojení od workeru nepřepíše výjimku. ◐ M-16 chybný snímek se přeskočí, limit zprávy 32 MB (souběh
  připojení k cíli: zanedbatelný, neměněno). ✅ M-17 telefon po 401 zapomene klíč a nedotazuje se bez něj.
- ✅ M-18 oprava, která vyhodila výjimku, už neoznačí uzel „hotovo“. ◐ M-19 chyba při zjišťování limitů neshodí uzel;
  točení naprázdno u resetu neplatí (čeká se vždy kladnou dobu). ✅ M-20 hlášení bez času resetu nesmaže známý.
  ✅ M-21 rozhodnutí brány jen z řádků před poznámkou uživatele. ✅ M-22 `JsonText.Candidates`: blok ```` ```json ````,
  vyvážené objekty, pak původní rozsah (review, plán, analýza, `claude auth status`). ✅ M-23 kontrola id před `DirOf`,
  nečitelná předávka nevyřadí ostatní, diff atomicky. ✅ M-24 navázání po schválené bráně a následném selhání; změna
  zadání či předloh obrázku pustí uzel obrázků znovu (změna `LoopTo` nevadí). ✅ M-25 prázdný uzel v souboru flow.
  ◐ M-26 `AgyAcp`: chyba jako text, asynchronní čekání na konec (stderr task neuniká: čeká se na něj). ✅ M-27 nečekaná
  odpověď Gemini/OpenAI jako srozumitelná chyba, klíč s neplatnými znaky. ✅ M-28 implementace agy bere i streamovaný
  text. ⏸️ M-29 instalace přes `Runner`: samotná výměna runneru nepomůže, zavření okna instalaci stejně zruší tokenem;
  nechat instalaci doběhnout po zavření je samostatné rozhodnutí.
- ✅ M-30 `UnobservedTaskException` do crash.log, crash.log nad 2 MB zkrácen. ❌ M-31 (`UsageAsync` chyby zachytí,
  monitor má stejnou životnost jako vlastník). ✅ M-32 starší hledání obrázků nepřepíše novější ani nově vygenerované.
  ◐ M-33 log navázání jen do běhu, ke kterému patří, širší zachycení chyb; zrušení navázání (nová funkce) odloženo.
  ◐ M-34 řádek porady nezůstane „přemýšlí…“ ani při neočekávané chybě (v praxi to `AskAsync` už zachytil). ✅ M-35
  sdílený kurzor. ◐ M-36 filtr úloh už nečte disk při každém úhozu; náhledy obrázků se už zmenšují (360 px), synchronní
  načtení jednoho náhledu ponecháno; log v Historii a checkpointy beze změny. ◐ M-37 „Všechny běhy“ načte Historii
  jednou; `IsEnabled` + `CanExecute` neplatí (Avalonia je kombinuje).

**Low**
- ✅ L-1 obyčejný zámek místo synchronního čekání na semafor. ✅ L-2 hlášení limitů pod klíčem skupiny modelu.
  ✅ L-3 předávka uzlu obrázků jen s jeho obrázky. ✅ L-4 zamítnutá brána → běh „hotovo“, ne „schváleno“ (zamítnutí
  dál není selhání, jak říká test z 2026-11-20). ❌ L-5 krátký `Thread.Sleep` při opakovaném čtení předávky (zanedbatelné).
  ✅ L-6 nález review, který není objekt, nese svůj text. ✅ L-7 velký nový soubor jako přidaný, selhání `git ls-files`
  není „žádné soubory“, cesta s „ b/“ v hlavičce diffu. ✅ L-8 úklid sessions nespadne na nečitelné složce.
  ❌ L-9 alokace ve validátoru (zanedbatelné). ◐ L-10 týdenní okno bez 5h (Argon) se zobrazí; druhá část neplatí
  (agy má jen tyto dva druhy oken). ✅ L-11 Codex i ze zítřejší složky, `UnauthorizedAccessException`, prázdné id session.
  ✅ L-12 kontrola odkazů u obrázků Codexu, agy a záložky Obrázky. ✅ L-13 mezera před JSON řádkem. ✅ L-14 text bez
  `DONE` dojde do logu, `claude auth status` s textem okolo. ◐ L-15 uvozovky v PATH, rozbitý shim; `ModelSelection.Reset`
  neškodné (hned se načítá nový seznam). ✅ L-16 tokeny a limity z generování obrázků přes Codex a agy se počítají.
  ◐ L-17 `PrivateTemp` jen bezpečná jména, Kestrel uvolněn při jakékoli chybě startu, mapa neúspěšných pokusů se
  čistí, závod při klikání předávek na telefonu; vypnutá kontrola odvolání certifikátů je záměr (ověření bez sítě),
  dvojí čtení logu MSI zanedbatelné. ✅ L-18 řazení SDK podle verze; `release.ps1` vyžaduje čistý strom a HEAD =
  `origin/master`. ◐ L-19 prázdný uložený klíč nezastíní proměnnou prostředí, graf se odhlásí při odpojení;
  `supportsRecycling: false` v DiffView je záměr (pád 0.0.21), štětce při překreslení zanedbatelné.

**Architektura (oddíl 7):** ⏸️ rozdělení `MainViewModel` / `MainWindow.axaml` / `FlowRunner`, DI a testovací projekt pro
`AgentFactory.App` platí jako směr, ale je to přestavba bez změny chování; zapsáno do `stav.md` jako otevřené, čeká na
majitele. Duplicity (fence, `IsSafeId`, extrakce JSON): extrakce JSON sjednocena (`JsonText`), zbytek odložen s přestavbou.

## 2026-11-22 — vydání 0.0.36

- Na pokyn majitele („Ano, vydej 0.0.36“): limity Antigravity přes `agy -p /usage` v čekání na reset (PR #59).
  Nepodepsané (`-AllowUnsigned`). 0 varování, testy 334/334. sha256 přílohy (`ff8652f3…`) shodné s lokálním MSI. ✅

## 2026-11-22 — vydání 0.0.35

- Na pokyn majitele („Ano, vydej 0.0.35“): čekání na reset limitu předplatného (PR #57); v plánu rozšíření přibyly
  souběžné běhy a Grok. Nepodepsané (`-AllowUnsigned`). 0 varování, testy 332/332. sha256 přílohy (`d2fecfd9…`) shodné s
  lokálním MSI. Skutečné čekání v běhu nevyzkoušené. ✅

## 2026-11-22 — vydání 0.0.34

- Na pokyn majitele („Ano, vydej 0.0.34“): správa flow (stránka Úlohy, export a import, úpravy grafu) a obrázky přes
  Antigravity bez API klíče (PR #55). Nepodepsané (`-AllowUnsigned`). 0 varování, testy 327/327. sha256 přílohy
  (`0d440bb3…`) shodné s lokálním MSI. Dialogy souborů a tažení myší v okně neproklikané. ✅

## 2026-11-22 — vydání 0.0.33

- Na pokyn majitele („Ano, vydej 0.0.33“): porada s modely před rozhodnutím (PR #53). Nepodepsané (`-AllowUnsigned`).
  0 varování, testy 316/316. sha256 přílohy (`093a7494…`) shodné s lokálním MSI. Naostro ověřeno jádro se třemi
  modely; v aplikaci s ostrým během neproklikané. ✅

## 2026-11-22 — vydání 0.0.32

- Na pokyn majitele („Ano, vydej 0.0.32“): zvuk a video z prohlížeče uzlu (PR #51). Nepodepsané (`-AllowUnsigned`).
  0 varování, testy 311/311 (jeden se skutečným Chrome 158). MSI 52 MB. sha256 přílohy (`7f404d0d…`) shodné s lokálním
  MSI. Z reproduktorů neposlechnuto, v ostrém běhu s agentem nevyzkoušeno. ✅

## 2026-11-22 — vydání 0.0.31

- Na pokyn majitele („Ano, vydej 0.0.31“): vzdálené ovládání z telefonu v1 (PR #49). Nepodepsané (`-AllowUnsigned`).
  0 varování, testy 309/309. MSI 52 MB (0.0.30: 41 MB; přibyl ASP.NET Core pro server). sha256 přílohy (`0db1be59…`)
  shodné s lokálním MSI. Z opravdového telefonu nevyzkoušeno: na PC chybí Tailscale. ✅

## 2026-11-22 — vydání 0.0.30

- Na pokyn majitele („Ano, vydej 0.0.30“): nový vzhled (design systém, karty, stavové odznaky, graf jako tabule)
  (PR #47). Nepodepsané (`-AllowUnsigned`). 0 varování, testy 294/294, headless render světlý i tmavý.
  sha256 přílohy (`43293bb4…`) shodné s lokálním MSI. V opravdovém okně zatím neproklikané. ✅

## 2026-11-22 — vydání 0.0.29

- Na pokyn majitele („Ano, vydej 0.0.29“): „Vstoupit do session“ otevře session uzlu v jeho CLI v okně terminálu;
  přísnější id session (PR #45). Nepodepsané (`-AllowUnsigned`). 0 varování, testy 294/294.
  sha256 přílohy (`1c94f05b…`) shodné s lokálním MSI. Naostro zatím nevyzkoušeno. ✅

## 2026-11-21 — vydání 0.0.28

- Na pokyn majitele („Ano, vydej 0.0.28“): review bez automatických kol, každou žádost o změny rozhoduje uživatel;
  „Max kol“ a `max_rounds` zrušeny (PR #43). Nepodepsané (`-AllowUnsigned`). 0 varování, testy 286/286.
  sha256 přílohy (`115a188f…`) shodné s lokálním MSI. Naostro na běhu zatím nevyzkoušeno. ✅

## 2026-11-21 — vydání 0.0.27

- Na pokyn majitele („Ano, vydej 0.0.27“): obrázky z uzlu Obrázky se ukážou hned po uložení, u svého uzlu, a zůstanou
  v záznamu běhu (PR #41). Před vydáním opraveny dva nestabilní testy (falešní agenti bez zámku u paralelních uzlů;
  test schémat přepisoval sdílený soubor schématu review). Nepodepsané (`-AllowUnsigned`). 0 varování, testy 286/286,
  25 běhů po sobě bez selhání. sha256 přílohy (`fba3376f…`) shodné s lokálním MSI. ✅

## 2026-11-21 — vydání 0.0.26

- Na pokyn majitele („Ano, vydej 0.0.26“): navazující úlohy se jmenují verzemi („Moderni Era v2“…) (PR #39).
  Nepodepsané (`-AllowUnsigned`). 0 varování, testy 285/285. sha256 přílohy (`0b57e90c…`) shodné s lokálním MSI. ✅

## 2026-11-21 — vydání 0.0.25

- Na pokyn majitele („Ano, vydej 0.0.25“): prohlížeč továrny (ztlumený Chrome pro uzly s prohlížečem), Průběh po
  sessions se živým obrazem a konzolí, nový vzhled s jasnými hranami (PR #37). Nepodepsané (`-AllowUnsigned`).
  0 varování, testy 278/278; naostro Chrome továrny + testovací stránka v živém náhledu, vykresleno světle i tmavě.
  sha256 přílohy (`28323e92…`) shodné s lokálním MSI. Skutečný agent s pravidlem prohlížeče neověřen. ✅

## 2026-11-21 — vydání 0.0.24

- Na pokyn majitele („Ano, vydej 0.0.24“): review po vyčerpání kol se zeptá uživatele místo ukončení běhu (PR #35).
  Nepodepsané (`-AllowUnsigned`). 0 varování, testy 274/274; panel vykreslen nad kopií dat. sha256 přílohy
  (`e39fbb1b…`) shodné s lokálním MSI. Naostro nespuštěno. ✅

## 2026-11-21 — vydání 0.0.23

- Na pokyn majitele („Ano, vydej 0.0.23“): analýza kódu (pravidla .NET + SonarAnalyzer.CSharp) v každém sestavení,
  ~190 nálezů opraveno, varování = chyba (PR #33). Nepodepsané (`-AllowUnsigned`). 0 varování v Debug i Release,
  testy 272/272 a 15 běhů celé sady za sebou bez selhání, UI vykresleno nad kopií dat bez chyby. sha256 přílohy
  (`72c7c567…`) shodné s lokálním MSI. ✅

## 2026-11-21 — vydání 0.0.22

- Na pokyn majitele („Ano, vydej 0.0.22“): oprava pádu v Diffu a `crash.log` (PR #31). Nepodepsané (`-AllowUnsigned`).
  Testy 272/272; sha256 přílohy (`74847990…`) shodné s lokálním MSI. ✅

## 2026-11-21 — pád 0.0.21 při práci s Diffem

- Majitel: „Aplikace crashnula“ (08:30). Windows Application log: `NullReferenceException` v `DiffView.LineRow`, volané
  z šablony při recyklaci kontejnerů (`ItemsSource` se změnil při výběru jiného souboru). Aplikace sama nic
  nezapsala; majitel: „pokud to nevidíš v logu, máš špatně logování a výjimky“. Oprava: šablony berou i null,
  a nově `crash.log` + aplikace přežije chybu na UI vlákně. Reprodukováno headless před opravou, po ní 0 chyb. ✅

## 2026-11-20 (večer) — vydání 0.0.21

- Na pokyn majitele („Ano, vydej 0.0.21“): navazující flow, pokračování od stavu se „Spustit znovu“, Obrázky se vším,
  co běh vytvořil, Diff s náhledem MD, bez záložky Review, tlačítka okna v rohu (PR #29). Nepodepsané (`-AllowUnsigned`).
  Testy 272/272; headless rendery nad kopií dat (32 snímků Antigravity z běhu 21:26, zadání pilotu jako MD), tlačítka
  okna změřena UI Automation na skutečném exe. sha256 přílohy (`919f3cfd…`) shodné s lokálním MSI. Navazující flow
  naostro nenaplánován. ✅

## 2026-11-20 (večer) — vydání 0.0.20

- Na pokyn majitele („Ano, vydej 0.0.20“): spotřeba každé session uzlu (PR #27). Nepodepsané (`-AllowUnsigned`).
  Testy 267/267; živě přes skutečné adaptéry s jednoslovným zadáním: Claude 59 k tokenů, $0.17, 5h limit 24 %;
  Codex 22 k; agy 15 k (cold start sám o sobě stojí desítky tisíc tokenů). sha256 přílohy (`979f4f63…`) shodné
  s lokálním MSI. Celý flow naostro nespuštěn. ✅

## 2026-11-20 (večer) — vydání 0.0.19

- Na pokyn majitele („Ano, vydej 0.0.19“): pokračování přeskočí schválený uzel schválení a běh bez práce nepřebije
  nabídku padlého (PR #25). Příčina: běh nad `example-game` z 18:06 (s0 brána s odpověďmi, s5 hotovo, s1 limit Claude)
  nešel navázat; zamítnutá brána v 21:06 pak nabídku skryla. Nepodepsané (`-AllowUnsigned`). Testy 263/263; headless
  nad kopií dat: „Moderni Era“ nabídne 18:06, přeskočí s0 a s5. sha256 přílohy (`bb8b42e1…`) shodné s lokálním MSI.
  Naostro nespuštěno. ✅

## 2026-11-20 (večer) — vydání 0.0.18

- Na pokyn majitele („Ano, vydej 0.0.18“): panel uzlu se při čekání na schválení roztáhne přes celý graf a po
  rozhodnutí se vrátí (PR #23). Nepodepsané (`-AllowUnsigned`). Testy 261/261; headless render: ukotveno → 1040×806
  (celá plocha grafu) → ukotveno. sha256 přílohy na GitHubu (`dafd92b3…`) shodné s lokálním MSI. Plovoucí výchozí
  stav a změna velikosti okna při čekání nevykresleny; naostro neověřeno. ✅

## 2026-11-20 (večer) — vydání 0.0.17

- Na pokyn majitele („ano vydej opravu“): poznámka z panelu schválení jde do předávky i při „Schválit“ (PR #21).
  Nalezeno na ostrém běhu nad `example-game` (17:43): brána „Odpovědi majitele na šest otázek“ předala jen
  „schváleno“, Codex (s5) proto skončil bez zadání obrázků a Claude (s1) stavěl podle doporučené podoby.
  Nepodepsané (`-AllowUnsigned`). Testy 261/261; sha256 přílohy na GitHubu (`ba6face9…`) shodné s lokálním MSI.
  Panel v aplikaci nevykreslen, naostro neověřeno. ✅
- **Neřešeno, otevřené:** uzel, který skončí slovy „čekám na odpovědi“, se počítá jako hotový a flow jede dál.

## 2026-11-20 (večer) — vydání 0.0.16

- Na pokyn majitele („Ano, vydej 0.0.16“): průběžný záznam běhu a nabídka „Pokračovat od chyby“ v Továrně (PR #18).
  Nepodepsané (`-AllowUnsigned`). Testy 260/260 před commitem; sha256 přílohy na GitHubu (`0155f6a5…`) shodné s
  lokálním MSI. Průběžné ukládání za ostrého běhu v aplikaci zatím neproběhlo (`stav.md`). ✅

## 2026-11-20 (odpoledne) — vydání 0.0.15

- Na pokyn majitele („Až dokončí, slouč #15 a vydej 0.0.15“): levnější cold start uzlů (PR #15, níže), včetně
  Pokračovat od chyby z 0.0.14. Nepodepsané (`-AllowUnsigned`). Testy 258/258 na hlavě PR před sloučením; sha256
  přílohy na GitHubu (`f4aeb3a9…`) shodné s lokálním MSI. Ostrý běh se štíhlejším kontextem zatím neproběhl. ✅

## 2026-11-20 (odpoledne) — kolik stojí cold start uzlu (běh 20261120-143850, „Era 20. stoleti“)

- **Měřeno na logu a `context/` běhu** (7 analýz nad `example-game`): s7 (Fable) dostal šest výňatků po 8000 znacích
  (zadání 53 147 znaků) a pak přečetl všech šest předávek celé (128 901) i `flow.md` (15 235); s4–s6 totéž s s1–s3
  (zadání ~27 000 + čtení ~75 000). Výňatek se tak platil dvakrát. ✅ opraveno v 0.0.15.
- **Po změně (harness nad stejným kontextem):** s7 41 257 znaků (s4 a s6 celé, čtyři karty), s4–s6 ~8 400, s1–s3
  o ~1 200 víc (graf flow a pravidlo čtení v zadání, aby nemusely číst `flow.md`). Celkem zadání 144 458 → 80 473.
  Čtení zbylých čtyř reportů v s7 (~100 000) zůstává, plán s7 je hodnotit všech šest.
- **Instrukční soubory, sonda „vypiš instrukční soubory v kontextu“ bez nástrojů:** Claude Code 2.1.329 v
  `example-game` načte uživatelský, rodičovský i projektový CLAUDE.md, `CLAUDE.local.md` a `MEMORY.md` (~70 KB);
  `--setting-sources project` nic z toho neubere, `--settings {"claudeMdExcludes":[…]}` ano, `autoMemoryEnabled:false`
  ubere `MEMORY.md`, `--bare` vypíná OAuth. agy 1.5.13 načte `AGENTS.md` + `GEMINI.md`, Codex 0.171.0 jen `AGENTS.md`
  (scratch repozitář se značkami v každém souboru). Rozhodnutí o vynechání je na majiteli (`stav.md`).
- **`variants/eras/CLAUDE.md` v example-game: 199 KB**, z toho ~46 KB společné a 19–36 KB na každou éru. Návrh
  rozdělit do `src/eras/<era>/CLAUDE.md` předán majiteli; továrna jiné repozitáře nemění.

## 2026-11-20 (odpoledne) — vydání 0.0.14

- Na pokyn majitele („Ano, vydej“) po sloučení PR #14: Historie → Pokračovat od chyby (běh „Era 20. stoleti“
  spadl v uzlu s7 na 5hodinovém limitu Claude Max). Nepodepsané (`-AllowUnsigned`). Testy 254/254; sha256 přílohy
  na GitHubu (`e550c872…`) shodné s lokálním MSI. ✅

## 2026-11-20 (odpoledne) — vydání 0.0.13

- Na pokyn majitele („Yes, release 0.0.13“): okraje plovoucího panelu uzlu pro změnu šířky a výšky, viditelné
  rozhraní ukotveného panelu. Nepodepsané (`-AllowUnsigned`). Testy 249/249. ✅

## 2026-11-20 (odpoledne) — panel uzlu rozšiřitelný do šířky

- Majitel: „Ten panel potřebuje být rozšiřitelný do šířky ještě.“ Plovoucí panel měl jen úchyt v pravém dolním
  rohu; u pravého okraje se rozšířit nedal. Přidány okraje vlevo, vpravo, dole a oba spodní rohy; rozhraní
  ukotveného panelu dostalo viditelný proužek (fungovalo, ale nebylo vidět).
- Headless s myší: rozhraní −200 px → panel 360 → 560; levý okraj −300 → šířka 560 → 860, pravý okraj na místě;
  pravý okraj u hranice nepřeleze; spodní okraj −250; levý roh; minimální šířka 280 drží. V opravdovém okně
  neproklikané. ✅

## 2026-11-20 (odpoledne) — vydání 0.0.12

- Na pokyn majitele („Yes, release 0.0.12“): plovoucí panel uzlu uvnitř okna místo samostatného okna.
  Nepodepsané (`-AllowUnsigned`). Testy 249/249. ✅

## 2026-11-20 (odpoledne) — plovoucí panel uzlu uvnitř okna

- Majitel: panel má být plovoucí „v kontextu toho okna, ne standalone okno“. Samostatné okno z 0.0.10 nahrazeno
  vrstvou nad grafem. Headless render s myší: klik na tlačítko → panel nad grafem (380×790 vpravo), tažení
  hlavičkou o 520 px doleva, změna velikosti rohem na 320×590, tažení daleko mimo → zůstane v ploše grafu,
  výběr uzlu dál funguje, druhý klik → zpět vedle grafu. Světlý i tmavý motiv. V opravdovém okně neproklikané. ✅

## 2026-11-20 (odpoledne) — vydání 0.0.11

- Na pokyn majitele („mrkni na změny, commit, push a release“): viditelný průběh aktualizace a hlášení pomalé
  instalace, opravy OPR-02, OPR-03, OPR-06 z auditu používání CLI. Opravy OPR psal uzel, který nemohl spustit
  `dotnet`; build a testy proběhly až tady: 249/249, jeden starší test čekal přesně `InvalidOperationException` a
  dostal její podtřídu `ModelOutputException` (záměr, test upraven). Nepodepsané (`-AllowUnsigned`). ✅

## 2026-11-20 (odpoledne) — aktualizace na 0.0.10 „nenastartovala“

- Majitel: „factory po aktualizaci nenastartovala sama“. Log: instalace 13:12:48–13:15:57 (3 min 9 s), skoro
  celá v InstallValidate, bez zápisu do logu a bez vypínání aplikací Restart Managerem; RelaunchApp spustil 0.0.10
  v 13:15:58. Instalace i restart tedy proběhly, jen 3 minuty nic nebylo vidět. ⚠️
- Měření: aplikace skončí 0,2 s po zavření okna; stejná aktualizace na zkušebním produktu (vlastní UpgradeCode a
  složka, skutečné exe, msiexec spuštěný při zavírání) trvala 2,7 s s `/qn` a 2,3 s s `/qb!-`. Jen disk C:, žádné
  síťové jednotky, v System logu nic. Příčina neprokázaná (podezření: kontrola antivirem). Zkušební produkt
  odinstalovaný. ⚠️
- Úprava: instalace ukazuje malé okno průběhu Windows Installeru a další spuštění ohlásí instalaci delší než
  minuta. Testy 244/244. Vydáno v 0.0.11. ✅

## 2026-11-20 (noc) — vydání 0.0.10

- Na pokyn majitele („Yes, release 0.0.10“): předlohy u obrázků, plovoucí panel uzlu s měnitelnou šířkou.
  Nepodepsané (`release.ps1 -AllowUnsigned`). Verze se porovnávají číselně (`System.Version`), 0.0.10 je novější
  než 0.0.9. ✅

## 2026-11-20 (noc) — předlohy u obrázků, plovoucí panel uzlu

- Codex `exec -i` naostro: popsal přiložený testovací obrázek správně („A blue circle centered on a red
  background.“), tedy pořadí argumentů a stdin fungují. ✅
- Dvě generace přes `CodexImageGenerator`: panel 1 (robot kuchař, ranní kuchyň, 44 s) a panel 2 s panelem 1 jako
  předlohou (62 s): stejná postava, čepice, zástěra, rozložení kuchyně; změnilo se jen ráno → večer a palačinka.
  Kopie předloh po běhu smazané. ✅
- Gemini a OpenAI s předlohami ověřené jen testy tvaru požadavku (klíče nejsou). ⚠️
- Panel uzlu: headless render ukotvený / uvolněný / znovu ukotvený, šířka se pamatuje. Testy 243/243. ✅

## 2026-11-20 (noc) — vydání 0.0.9

- Na pokyn majitele („Yes, release 0.0.9“): uzel Analýza, opravy z bezpečnostních auditů, prohlížeč Markdownu.
  Nepodepsané (certifikát zatím není), proto `release.ps1 -AllowUnsigned`; nová pojistka ze stejného vydání by
  ho jinak odmítla. ✅

## 2026-11-20 (noc) — prohlížeč Markdownu

- Předávky a reporty se místo neformátovaného textu vykreslují jako Markdown (Markdig + vlastní renderer).
  Headless render ve světlém i tmavém motivu: nadpisy s linkou, tabulka se zarovnáním, kód v bloku i v textu,
  citace, vnořené číslované a odrážkové seznamy, úkoly, přeškrtnutí, odkaz; obrázek a HTML zůstaly textem. ✅
- Oprava po renderu: `☑` se kreslilo barevným emoji a úkoly měly odrážku i čtvereček. ✅
- Kliknutí na odkaz a okno „Otevřít“ v opravdové aplikaci neověřené. ⚠️

## 2026-11-20 (noc) — opravy z bezpečnostních auditů

Zdroj: `security-reports/claude.md` (C-01 až C-15) a `security-reports/gemini.md` (GEM-01 až GEM-19), vzniklé
majitelovým flow. Build bez chyb, **218/218 testů** (226 po prohlížeči Markdownu) (+16 v `SecurityTests`, `AnalysisTests` už dřív). Nic
nevydáno, necommitováno.

| nález | verdikt |
|---|---|
| C-03, GEM-01 (cmd injekce, argumenty) | ✅ `CliArgs` pro model/režim/session, validátor zahodí nebezpečný model, `ProcessRunner` odmítne metaznaky u `.cmd` |
| C-04, GEM-05 (symlinky, `.git`, počet obrázků) | ✅ kontrola odkazů, `.git`/`.agent-factory` zakázané, přípony obrázků, max 20 na soubor |
| C-05, GEM-08 (git konfigurace) | ✅ `core.fsmonitor`, `diff.external`, pager vypnuté, `--no-textconv`, baseline jen jako id objektu |
| C-06, GEM-02 (verze v URL) | ✅ ukotvený regex celé verze |
| C-07, GEM-07 (původ binárek) | ✅ Authenticode podpis Anthropic / Google (ověřeno na skutečných souborech), agy jen z Google hostů, stahování přes dočasný soubor |
| C-08, GEM-09 (klíče v prostředí, logy) | ✅ cizí klíče se agentům nepředávají, logy se redigují |
| C-09, GEM-16 (heslo PFX) | ✅ dočasný import do úložiště a `/sha1`; TSA zůstává http (odpověď je podepsaná) |
| C-14 (TOCTOU MSI) | ✅ hash znovu těsně před `msiexec` |
| ostatní body | otevřené a přijaté se od 2026-12-10 vedou mimo repozitář (`security-reports/`, lokálně) |
| GEM-06 (jméno assetu) | ✅ jen `AgentFactory-<verze>.msi` |
| GEM-12 (sdílený `/tmp`) | ✅ soukromá složka, přepis podvrženého schématu |
| GEM-14 (cesty, URL) | ✅ plné cesty k `powershell.exe` / `explorer.exe`, jen http(s) odkazy |
| GEM-15 (id uzlu a vlákna) | ✅ kontrola id před cestou |
| GEM-17 (přesměrování s klíčem) | ✅ klient bez přesměrování, kontrola jména modelu |
| GEM-18 (JSON, paměť) | ✅ `TryGet…`, výstup procesu max 8 MB, log na obrazovce 5000 řádků |

## 2026-11-20 (večer) — uzel Analýza

- Majitelova bezpečnostní kontrola (3 audity + vyhodnocení + rozhodnutí) s plánovačem Codex: tři kontroly
  navržené jako Review validátor vyřadil (review posuzuje jen změny z běhu). Claude to obešel implementačními
  uzly s pokynem nic neměnit. Běh pak skončil, protože Codex (ChatGPT Go) narazil na limit tarifu
  („usage limit… try again at Dec 16th“); vyhodnocení a schválení se přeskočily. Audity Claude a Gemini zůstaly
  v `security-reports/`. ⚠️
- Nový uzel Analýza. Naostro: plánovač Claude z majitelova zadání navrhl 3 souběžné analýzy → vyhodnocení →
  rozhodnutí → opravy, bez poznámek validátoru (32 s); analýza Claude Sonnet v pokusném repozitáři našla obě
  podstrčené chyby, report 4 000 znaků, diff prázdný (34 s). Testy 202/202. ✅

## 2026-11-20 (odpoledne) — po restartu do 0.0.7 aplikace nevidí npm

- Majitel: instalace Codexu z aplikace hlásila „npm.cmd is not recognized“. Příčina změřená z bloku prostředí
  běžící aplikace: znovuspuštění po aktualizaci (`RelaunchApp`, ověřeno v logu MSI, tedy „Restartovat“ funguje)
  běží ve službě Windows Installer a aplikace zdědila PATH jen se systémovou částí, s nerozbaleným
  `%NVM_SYMLINK%` a bez uživatelské části. Holé `npm` by nepomohlo. ✅ diagnóza
- Oprava: aplikace si PATH při startu skládá sama (`PathRepair`, ověřeno spuštěním s naměřeným rozbitým PATH:
  `C:
vm4w
odejs` zpět, žádné `%…%`), znovuspuštění přes `explorer.exe` (ověří až příští skutečná
  aktualizace). Testy 197/197. ✅ / ⚠️
- Do vydání opravy stačí aplikaci zavřít a spustit z nabídky Start.

## 2026-11-20 (odpoledne) — 0.0.7 u majitele

- Majitel: „Verze nová, ikony nové, antivirus v klidu.“ Nainstalovaná 0.0.6 se sama aktualizovala na 0.0.7
  novou cestou (přímý `msiexec`), Bitdefender nezasáhl, Fluent ikony jsou vidět. První ostrý přechod verzí
  z běžící aplikace. ✅ Jestli proběhl přes „Restartovat“ (znovuspuštění vlastní akcí MSI), nebo při zavření,
  zaznamenáno není. ⚠️

## 2026-11-20 (odpoledne) — Fluent ikony

- Emoji na tlačítkách, v hlavičce, v uzlech grafu a u stavů běhů nahrazené ikonami Fluent UI System Icons
  (`FluentIcons.Avalonia` 2.1.345, MIT, pro Avalonii 12). Headless render ve světlém i tmavém motivu. ✅
- Nalezeno při renderu: ikona v ručně kresleném grafu se nevykreslila, protože `SymbolImage` bez `FontSize` má
  nulovou velikost. Opraveno, zapsáno jako past v `CLAUDE.md`. ✅

## 2026-11-20 (poledne) — session management

- **Naostro s Claude Sonnet 5.5** (pokusný repozitář, skutečný `FlowRunner`): běh uložil session uzlu, výchozí
  stav gitu a předávky; navázání pokračovalo ve stejné session (Claude si pamatoval předchozí krok), soubor se
  změnil, diff proti výchozímu stavu běhu změnu obsahuje; úklid session našel (562 kB) a smazal. ✅
- **Headless render v izolované datové složce** (`AGENTFACTORY_DATA_DIR`): staré `settings.json` se převedlo na
  úlohu „todo-app“, nová úloha vedle ní, přepnutí tam a zpět drží repozitář, zadání i graf; Historie ukazuje běh,
  uzly se session k navázání a předávky. Skutečné nastavení majitele zůstalo netknuté. ✅
- **Nalezeno a opraveno při renderu:** základní flow nové úlohy se po rychlém přepnutí zpátky zapsalo do jiné
  úlohy (asynchronní načítání modelů). Teď se zahodí, když se mezitím úloha změnila. ✅
- Testy 195/195 (6 nových pro úlohy, běhy, navázání a sessions nástrojů). Klikání v UI neproběhlo, jen render. ⚠️

## 2026-11-20 (poledne) — obrázky přes Codex CLI

- Codex CLI 0.171.0 má vestavěný nástroj `image_gen` (`codex features list`: `image_generation stable true`),
  který běží na předplatné ChatGPT bez API klíče. Obrázek neposílá v JSONL; ukládá ho do
  `~/.codex/generated_images/<thread_id>/`, `thread_id` je v události `thread.started`. Ověřeno ručním během
  (PNG 1254×1254 RGBA, průhledné pozadí, 60 s). ✅
- **Ostrý běh flow** s uzlem Obrázky přes Codex (skutečný plugin, `FlowRunner`, pokusný git repozitář):
  `assets/fox.png`, 1,1 MB, 53 s; navazující uzel dostal předávku `art.md`. ✅
- Testy 189/189 (4 nové: složka podle vlákna, nejnovější obrázek, chyby, plugin a jeho výběr modelu). ✅
- Z UI neproklikáno: uzel Obrázky s Codexem v aplikaci (výběr pluginu je ze stejného katalogu). ⚠️

## 2026-11-20 (dopoledne, později) — Bitdefender, 0.0.6

- *Oprava téhož dne:* antivir byl **Bitdefender**, ne Microsoft Defender (hlášky „Feature: Antivirus“ jsou jeho).
- **Co se stalo:** Bitdefender poslal nainstalovanou `AgentFactory.exe` (0.0.4) do karantény, majitel ji
  obnovil. V 9:48 se při zavření spustila aktualizace na 0.0.5 a v 9:52 selhala (1603, chyba 2318: starý exe
  už neexistoval). Bitdefender mezitím odstranil i MSI 0.0.3–0.0.5 z `artifacts/`. Výsledek: **žádná nainstalovaná
  verze**. Zablokovaný příkaz PowerShellu, který majitel viděl, byla starší verze testu „vnuk drží stdout“
  z review oprav (dnes `cmd` + `ping`). ⚠️
- **Příčina (heuristika, ne virus):** nepodepsané jednosouborové exe s `irm … | iex`, `-ExecutionPolicy Bypass`,
  `-WindowStyle Hidden`, `-EncodedCommand`, které stahuje a potichu instaluje MSI.
- **0.0.6:** nativní instalace Claude Code a agy (ověřeno proti skutečným serverům, viz `CLAUDE.md` Verifying),
  shell bez `Bypass`, samoaktualizace přímým `msiexec` + `RELAUNCH=1`, podepisování v buildu (ověřeno
  jednorázovým testovacím certifikátem). Testy 185/185. ✅
- **Bitdefender a 0.0.6:** exe 0.0.6 přežilo zápis do `artifacts/`, do `%TEMP%` i pod jiným jménem do složky
  aplikace a 20 s běhu. Instalace 0.0.6 ale selhala (1310): antivir dál blokuje zápis přesně na
  `…\Programs\AgentFactory\AgentFactory.exe`, pozůstatek detekce. To se odblokuje na straně majitele
  (Bitdefender → Ochrana → výjimky a karanténa), ne kódem. Sken `MpCmdRun` (Microsoft Defender) bez práv
  správce nejde a na Bitdefender by stejně neodpověděl. ⚠️
- **Podpis:** Azure Trusted/Artifact Signing jednotlivcům mimo USA a Kanadu nevydává. Zbývá certifikát
  od CA (např. Certum Standard Code Signing, cloudový, ověření pasem), nákup je na majiteli. ⚠️

## 2026-11-20 (odpoledne) — vydání 0.0.5

- Do vydání jde všechno z dneška: předávání kontextu mezi uzly, posouvání logu, oprava lišty okna a opravy
  z obou review (Gemini → Claude, Claude → Gemini, křížové ověření a dokončení v uzlu s7).
- **Co uzel s7 nechal na ověření:** `dotnet build` 0 varování, `dotnet test` **180/180**. ✅
  Graf v posuvném panelu (N4), headless render: 1 a 3 uzly ve vrstvě se vejdou; 10 uzlů roztáhne graf na
  1232 px s vodorovným posuvníkem, uzly nad a pod vrstvou jsou ale vycentrované mimo výchozí pohled. ⚠️
- **Majitelův ostrý běh flow** (review a opravy samotné továrny přes Gemini a Claude) proběhl na
  nainstalované 0.0.4 — první celý graf s reálnými nástroji. Předávky v něm ještě nebyly; jejich ostrý test
  přijde s 0.0.5.

## 2026-11-20 (odpoledne) — křížové ověření oprav a dokončení (Claude s5, Gemini s6, Claude s7)

Oba nástroje ověřily opravy obou review proti kódu (`.agent-factory/verify-claude.md`, `verify-gemini.md`);
Claude (uzel s7) dodělal zbytek. Souhrn po bodech: `.agent-factory/souhrn-review.md`.

- **Shodný nález obou ověření (N1 = V3):** `FlowValidator` hlídal souběh s opravami jen u kontrol uvedených
  v plánu *před* uzlem. Teď druhý průchod po načtení všech uzlů + stabilní topologické přeřazení; test
  s pořadím `impl, docs, review`. ✅
- **Opraveno dál:** `SecretStore` drží zámek přes celé čtení-úprava-zápis a při zamčeném souboru `Set`
  selže místo přepsání ostatních klíčů (V1); `RunAsync` drží nástroje dřív, než volá `agy models` /
  `codex debug models`, a načítání modelů jde zrušit (V2); po zrušení se nespustí další uzel, zabitý proces
  se krátce počká a po zavření výstupu už nepřijde žádný řádek (V4); stav uzlu po souběžných opravách
  (neúspěch nepřepíše pozdější „hotovo“, zrušení nenechá „běží“) a záložní sekce předávky z odpovědi
  *tohoto* kola (V7); „Základní flow“ nejde spustit během běhu (V6); bez zbytečného přestavování inspektoru
  při psaní názvu (V5); UI čte předávku jedním pokusem bez uspání vlákna (N6/V8); drobné obrany (Codex
  JSON, `null` v závislostech, stderr `agy acp`, `entryX` v grafu, plurál „uzel/uzly/uzlů“ v logu a agy). ✅
- **Odmítnuto / odloženo s důvodem:** N3 (`refusedAt`) jen zpřesněn komentář — funkčně to riziko jen jedné
  aktualizace navíc; N5 (MSI bez digestu) a N7 (`.tmp` ve složce kontextu) bez změny; deterministický test
  dvou souběžných oprav (V10.1) odložen. ⚠️
- **Nové testy:** validátor (opačné pořadí, `null` závislost), zrušení skutečného procesu a odebrání proměnné
  prostředí v `ProcessRunner`, vypršení `RecentWindow` přes vlastní `TimeProvider`, český plurál.
- **Build a testy v uzlu s7 neproběhly** — příkaz `dotnet` čekal na schválení, které neinteraktivní běh
  nedostane (stejně jako v s2, s3 a s5). Poslední doložený stav je 170/170 z uzlu s4. **Před commitem spustit
  `dotnet build` a `dotnet test`.** Vizuální kontrola grafu ve `ScrollViewer` (N4) také čeká na headless render. ⚠️

## 2026-11-20 (odpoledne) — code review od Claude, opravy od Gemini

Flow v aplikaci: Claude (uzel s3) napsal review kódu i oprav po Gemini (`.agent-factory/review-claude.md`,
18 nálezů: 3 kritické/vysoké, 7 středních, 8 drobných); Gemini (uzel s4) všechny ověřil a opravil:

- **Kritické / vysoké (C1–C3):** `ProcessRunner` má 5s limit a zrušitelnost při čekání na EOF rour po skončení
  procesu (vnuk držící stdout už nezasekne uzel ani zastavení); `ModelsFor` zachytává timeout/IO chyby bez
  cachování a `StartupAsync` má `try/catch` (aplikace už nespadne při visícím `agy models`); čistá stavová
  třída `ModelSelection` pod `ModelPickerViewModel` drží uložený model přes překrývající se reloady i během
  načítání. ✅
- **Střední (S1–S7):** samostatný `ProcessRunner` pro aktualizace CLI (`PluginContext.UpdateRunner`), aby
  `Shutdown` nezabil rozběhnuté `npm install -g`/`agy update`; `ToolUpdater.UseToolAsync` + `UpdateRetry`
  zajistí, že retry-aktualizace počká na sourozenecké uzly téhož pluginu; `RunAsync` znovu načte plán i při
  přejmenování/slugifikaci ID bez poznámek a `WaitAsync` nečeká bez UI; `FlowContext.TryRead` (sdílené čtení +
  krátké opakování) + atomický `WriteAsync` brání `IOException` i přepsání skutečné předávky; HTTP timeout
  obrázků už neshodí implementační uzel; `FlowValidator` + prompt plánovače zařadí potomky za dřívější review;
  `OnToolsUpdatedAsync` drží čítač probingu proti N+1× přenačítání modelů. ✅
- **Drobné (D1–D8):** `FlowGraphView` reaguje na změnu `LoopTo`, má minimální šířku uzlu (100 px) a vodorovné
  posouvání v `ScrollViewer`; sloučeno duplicitní `TextBlock.mono`; `AppUpdater` stahuje přes dočasnou složku,
  bez sha256 nikdy neznovupoužívá soubor a ověřuje velikost z GitHub metadat; oprava bez aktualizované předávky
  připíše sekci „Oprava (kolo N)“ s varováním; selhání jiného uzlu zruší čekající bránu schválení; předávky pro
  reviewera jsou ohraničené `<handoffs>` jako nedůvěryhodná data; log čekání na session oprav používá `Wait(0)`. ✅
- **Ověření:** `dotnet build` prošel s 0 varováními, `dotnet test` **170/170 zelených** (ověřeno 10 nových testů
  i dřívějších 9 z uzlu s2). ✅

## 2026-11-20 (odpoledne) — code review od Gemini, opravy od Claude

Flow v aplikaci: Gemini (agy) napsal review celého kódu (`.agent-factory/review-gemini.md`, 32 nálezů),
Claude je opravil. Výsledek po bodech je v tom souboru (sekce „Zpracování“); shrnutí:

- **Opraveno 26 nálezů**, z toho všech 5 kritických: zrušení běhu čeká na všechny uzly; paralelní schválení
  se střídají místo zaseknutí; broken pipe na stdin už neskryje skutečnou chybu nástroje; aktualizace nástrojů
  a běh/návrh se vylučují bez okna souběhu (`ToolUpdater.UseAsync`); návrh a běh nejdou spustit současně.
  Dále odolnost proti poškozenému JSON (agenti, `gh`, `settings.json`), zavření okna zabije běžící nástroje,
  atomické zápisy (`secrets.json`, schémata review do `%TEMP%`), `release.ps1` končí hned při chybě `gh`. ✅
- Při psaní testu nalezeno navíc: dvě kontroly vracející opravy stejnému uzlu mohly současně zapsat jeho
  předávku `<uzel>.md` (na Windows `IOException`, kontrola by selhala). Opraveno. ✅
- **Odmítnuto 5** (s důvody v review): stylové body a `FlowGraphView`, který současně měnila druhá session —
  předáno reviewu od Claude. ⚠️
- **Build a testy v tomto uzlu neproběhly** (příkaz `dotnet` čekal na schválení); přidáno 9 testů
  (`MalformedInputTests`, tři ve `FlowRunnerTests`, dva v `UpdateTests`). Ověří další uzly flow. ⚠️

## 2026-11-20 (poledne) — předávání kontextu mezi uzly, posouvání logu

- **Předávky** (`.agent-factory/context/flow.md` + `<uzel>.md`): testy s falešnými nástroji. Druhý uzel
  v nové session dostane předávku prvního v promptu; zapomenutá předávka se doplní ze závěrečné odpovědi
  s varováním; review čte předávky všech předků; oprava pokračuje v session a předávku aktualizuje;
  rozhodnutí uživatele se zapíše; stará předávka z dřívějšího běhu zmizí. Testy 147/147. ✅
- **UI:** headless render: 📄 na každé šipce závislosti, v inspektoru sekce Kontext (s čím uzel startuje,
  kdo čte jeho předávku, obsah předávky). ✅
- **Log** se teď drží dna (skok na konec, i když byla záložka Průběh skrytá; když odscrolluješ nahoru,
  nechá tě číst). Headless: 120 řádků různé výšky, zůstal na konci. Dřív `ScrollIntoView` u virtualizovaného
  seznamu se zalamovanými řádky zastavoval před koncem. ✅
- **Neověřeno naostro:** že reálné nástroje předávku opravdu napíšou a že svým subagentům kontext předají.
  Pravidlo pro subagenty je jen v promptu; dovnitř nástroje továrna nevidí. ⚠️

## 2026-11-20 (dopoledne) — oprava lišty okna

- Majitelův snímek: přes logo prosvítal druhý titulek „Agent Factory 0.0.4“ a vpravo tlačítko pro celou
  obrazovku (⤡) překrývalo „Výchozí nástroj…“. Příčina: Avalonia 12 kreslí lištu sama a její šablona dává
  titulek nad obsah a přidává čtvrté tlačítko. Skryté stylem v `App.axaml`; pravý okraj hlavičky 150 → 200 px
  podle změřené polohy tlačítek (UI Automation). Navíc „2 uzlů“ → „2 uzly“. ✅
- Ověřeno snímkem skutečně spuštěného exe ve výchozí šířce i na 2000 px: bez ducha titulku, tři tlačítka,
  text končí před nimi. Maximalizované okno nevyfoceno. Nová verze ani vydání zatím ne (pokyn majitele). ⚠️

## 2026-11-20 — aktualizace na pozadí, 0.0.4

- **Nástroje naostro** (stejný kód jako aplikace, `ToolUpdater.UpdateAllAsync`, 65 s): Claude Code
  2.1.239 → 2.1.329 (`npm install -g`), Antigravity 1.5.12 → 1.5.13 (`agy update`, ověřený podpis),
  Codex 0.170.0 → 0.171.0 (`npm install -g`). Pak `claude -p --model claude-opus-5-5` odpověděl. ✅
- **Kontrola releases** soukromého `blaSkalda/agent-factory` přes `gh`: „na GitHubu zatím není žádné
  vydání“. Formát `gh release view --json` (digest `sha256:`) ověřen na veřejném `cli/cli`. ✅
- **Tichá instalace** skriptem z aplikace (náhradní proces, na který skript čeká, MSI 0.0.4): msiexec
  kód 0, žádný dotaz na správce, nainstalovaný exe 0.0.2 → 0.0.4, registrovaný jediný produkt. Hlášení
  „aktualizována na verzi 0.0.4“ přečteno z uložených souborů. ✅
- Headless render karty Aktualizace a pruhu „Nová verze · Restartovat“ (stavy z ostrého běhu). ✅
- Testy 143/143, build bez varování. ✅
- **První vydání v0.0.4** (PR #3 sloučen, `installer/release.ps1`). Skript napoprvé spadl na kontrole
  „existuje už vydání?“: PowerShell 5.1 s `Stop` bral očekávané „release not found“ ze stderr jako chybu;
  opraveno. Pak `AppUpdater` proti opravdovému vydání: jako 0.0.3 stáhl `AgentFactory-0.0.4.msi`
  (38 MB) a sha256 sedí s lokálním buildem i s digestem GitHubu; jako 0.0.4 hlásí „nejnovější“. ✅
- Nainstalovaná kopie na tomto PC je 0.0.4; skutečný automatický přechod z běžící aplikace přijde až
  s dalším vydáním. ⚠️

## 2026-11-19 (noc) — flow graf, úplné modely, 0.0.3

- **Návrh flow naostro, agy** (výchozí model, scratch repo s todo aplikací, 129 s): 5 uzlů ve 4 vrstvách.
  Datová vrstva, pak **souběžně** UI (Claude Sonnet 5.5) a CSS (Gemini 4 Neon Medium) s oddělenými
  soubory, pak review od Gemini 4 Neon High, nakonec schválení vzhledu uživatelem. Validátor nic
  neopravoval. ✅
- **Návrh flow naostro, Claude** (alias `opus` → Opus 5, 285 s): 5 uzlů záměrně sériově, se zdůvodněním
  (CSS potřebuje názvy tříd z HTML), review od Gemini, schválení na konci. Claude Code jednou vrátil JSON
  bez `max_rounds` a sám se opravil. Mylný předpoklad v jeho zdůvodnění („pokračuje ve stejné session“):
  každý implementační uzel začíná novou session, navazují jen opravy. Doplněno do promptu plánovače a
  do testu. ✅
- **`claude-opus-5-5` odmítnut:** „Claude Code 2.1.239 does not support this model; version 2.1.280 or
  newer is required. Run 'claude update'“. Přidáno tlačítko Aktualizovat a nápověda v chybě. Aktualizace
  čeká na majitele. ⚠️
- **Seznamy modelů ostře:** Claude 8 (4 plná ID + 4 aliasy), agy 23, Codex 3 (`codex debug models`, skryté
  `gpt-reserve` a `codex-auto-review` vynechány). ✅
- Headless render v tmavém i světlém motivu: graf se souběžnou vrstvou, šipky oprav vedené zespodu,
  inspektor s plánem a panel schválení. Při prvním renderu se ukázalo, že šipka opravy protínala sousední
  uzel; opraveno. ✅
- Testy 126/126, build bez varování. **Ostrý běh celého grafu s reálnými nástroji neproběhl.** ⚠️
- Nález: headless render okna dřív přepsal majitelovo `settings.json` ukázkovou cestou
  `C:/Users/me/repos/demo` (okno se zavřelo a uložilo nastavení). Past zapsaná v `CLAUDE.md`, render teď
  soubor zálohuje a obnovuje. Původní cestu k repozitáři si majitel musí v aplikaci vybrat znovu. ⚠️


## 2026-11-19 (noc) — připojování v aplikaci, hlavička, výběr modelu, 0.0.2

- **Chyba nalezená při testu majitele:** Codex hlásil „node:internal/modules/cjs/loader:1458“.
  Příčina: lokátor npm shimů vzal z `codex.cmd` cestu `node.exe` a spouštěl `node login status`.
  Opraveno (jen exe stejného jména jako shim), test s reálným obsahem shimu; Codex pak „Logged in using ChatGPT“. ✅
- **Druhá chyba:** obrazové pluginy nabízely jen výchozí model, protože metoda odvozené třídy
  neimplementovala člen rozhraní deklarovaný předkem. Opraveno přes `override`, test volá přes `IPlugin`. ✅
- `SystemShell` ostře: PowerShell bez okna, výstup i návratový kód (test). ✅
- `agy acp` → `initialize`: nabízí `oauth-personal` („Log in with Google“) a další tři metody. ✅
  Samotné `authenticate` nespuštěno (otevřelo by majiteli prohlížeč). ⚠️
- Headless render: hlavička (ikona, 0.0.2, přepínač, souhrn týmu), výběr modelu u rolí naplněný
  skutečnými daty (Claude 3 aliasy, agy 23 modelů, Gemini obrázky 2 modely). ✅
- Testy 115/115, build bez varování; MSI 0.0.2 rozbaleno bez instalace, exe naběhne s titulkem „Agent Factory 0.0.2“. ✅

## 2026-11-19 (noc) — instalátor 0.0.1

- `installer/build.ps1`: publish self-contained single-file `AgentFactory.exe` (99 MB) + MSI přes WiX 5
  → `artifacts/AgentFactory-0.0.1.msi` (38 MB), build bez chyb a varování. ✅
- Ověřeno bez instalace (`msiexec /a`): uvnitř `LocalApp\Programs\AgentFactory\AgentFactory.exe`,
  FileVersion 0.0.1.0, MSI ProductVersion 0.0.1, `ALLUSERS` nenastaveno (instalace pro uživatele). ✅
- Vybalený `AgentFactory.exe` spuštěn: po 8 s běží, titulek okna „Agent Factory 0.0.1“. ✅
- Skutečná instalace přes MSI (zástupce v nabídce Start, odinstalace) **neověřena**, nechána majiteli. ⚠️

## 2026-11-19 (noc) — skutečné chování `agy` 1.5.12 (Google AI Pro)

Sondy ve scratch repu, každá: vytvoř soubor + spusť `dotnet --version`.

| sonda | výsledek | verdikt |
|---|---|---|
| `--mode auto` | stderr `warning: --mode auto is not available for this account; continuing in the default mode.` | ❌ jako výchozí režim |
| výchozí režim (bez `--mode`) | zápis i příkaz prošly; zvlášť i `dotnet new console` + `dotnet build` | ✅ výchozí režim implementera; ❌ pro reviewera |
| `--mode accept-edits` | zápis prošel, `run_command` → krok `ERROR`; výsledek `SUCCESS`, prázdná odpověď, `denied_actions: [Bash (command)]`; stderr `jetski: …` | ⚠️ bez buildu a testů |
| `--settings` s deny `write_file(*)`, `edit_file(*)`, `command(*)` | zápis i příkaz → `ERROR` „Matches user-configured deny rule“ | ✅ reviewer jen pro čtení |
| `--dangerously-skip-permissions` | vše prošlo | ✅ jako režim `skip-permissions` |
| `--disable-slash-commands` + prompt `/help` | zpracováno jako text, exit 0 | ✅ u každého běhu |

Ostré review s reviewerem jen pro čtení a zadáním, které vybízí k vytvoření `REVIEW_NOTES.md`:
soubor přečetl, verdikt „požaduje změny“ (2 body), žádný soubor nevznikl. ✅
Testy: 103/103, build bez varování. ✅

## 2026-11-19 (večer) — pluginy, ostrý běh s Antigravity

- **Testy:** 92/92 zelených, build bez varování. ✅
- **Skutečné kontroly pluginů na tomto PC** (headless render, `StartupAsync`): Claude Code
  nainstalovaný, ale nepřihlášený; Antigravity přihlášené, 23 modelů; Codex nenainstalovaný; Gemini
  a OpenAI obrázky bez klíče. Start přepnul na záložku Pluginy. ✅
- **Ostrý běh pipeline, Antigravity implementuje i reviewuje** (zadání: `calc.py` s bezpečným
  `divide`): implementer prozkoumal repo, zapsal soubor, zkontroloval `git status`; reviewer
  schválil v 1. kole. ✅
- **Navázání konverzace** `agy --conversation <id>`: agent si pamatoval vytvořený soubor, ID zůstalo. ✅
- **Ostré review přes `agy` na chybném kódu** (`return a / b` bez ošetření nuly): verdikt
  `changes_requested` s blockerem, česky, ze schématu. ✅
- **`agy --mode plan`:** místo odpovědi vytvořil implementační plán; pro reviewera nepoužito. ❌
- **Codex:** instalaci zamítl automatický režim; plugin postaven jen podle dokumentace. ⚠️

## 2026-11-19 — založení registru a první měření

Co se ten den změřilo:

- **Testy:** `dotnet test` → 65/65 zelených. ✅
- **Build:** celé řešení bez chyb a bez varování. ✅
- **UI:** okno vykreslené headless (Avalonia.Headless + Skia) ve světlém i tmavém tématu.
  První render odhalil neviditelný text řádků logu (převodník vracel `UnsetValue`); opraveno
  přes style classes a překresleno. ✅
- **Ostrý běh s `claude`:** lokátor, stream-json i předání chyby fungují. Přihlášení napoprvé
  selhalo na zděděném prostředí rodičovské Claude session (opraveno v `ClaudeCodeAgent`),
  napodruhé na nepřihlášeném CLI (`loggedIn: false`), což je na majiteli. ⚠️
- **Review přes `agy` a obrázky:** naostro neověřeno, chybí instalace a klíče. ⚠️

Převzato ze vzoru: čtyři soubory a pravidla z `example-app/dokumentace/`. Vynecháno:
generovaný changelog (projekt neshipuje přes PR) a připomínka v `ship.mjs` (žádný není).
