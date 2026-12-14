# Kontrola soukromí před zveřejněním

## Každý nový klon

Z kořene repozitáře spusť v důvěryhodné verzi kódu následující příkazy. Potřebuješ Git a Python 3.9 nebo novější. Podle systému použij místo `python` příkaz `python3` nebo cestu k interpretu.

```sh
python -I tools/privacy.py install
python -I tools/privacy.py check
python -I tools/test_privacy.py -v
```

Instalace stáhne Gitleaks 8.30.1 z oficiálního vydání, ověří SHA‑256 pro operační systém a architekturu a uloží nástroj do společného adresáře Gitu. Pro instalaci bez sítě přidej `--archive CESTA_K_ARCHIVU`. Stejný příkaz zopakuj po změně skeneru, pravidel nebo cesty k Pythonu. Git spouští prověřenou kopii skriptu z adresáře Gitu. Hooky platí pro tento klon i jeho worktrees. Existující cizí hooky ani vlastní `core.hooksPath` instalátor nepřepisuje. V takovém případě použij `setup` a do svého správce hooků zapoj režimy `pre-commit`, `commit-msg` a `pre-push` se stejnými vstupy jako v Gitu.

V [nastavení GitHubu](https://github.com/settings/emails) zapni soukromí e-mailu a blokování pushů prozrazujících adresu. Pro tento klon nastav `git config --local user.email` na vlastní alias GitHubu s doménou `users.noreply.github.com`. Na `master` se dá dostat jen přes pull request (squash nebo rebase) s úspěšnou kontrolou `privacy`; před odesláním zkontroluj cílové větve.

## Co se kontroluje

- `pre-commit` kontroluje autora, committera a obsah změněných souborů v indexu. Pracuje i s částečně přidanými změnami. `commit-msg` kontroluje zprávu.
- `pre-push` kontroluje všechny odesílané větve a tagy, jejich předky, taggery a zprávy. Přijme pouze historii s jediným veřejným kořenem. Kontrola se vztahuje na všechny cíle. Starý soukromý archiv spravuj v odděleném klonu. Z tohoto klonu neodesílej hromadně všechny tagy ani větve.
- `check` prověří historii HEAD. Nezahrnuje necommitnuté soubory. Pro kontrolu indexu použij `python -I tools/privacy.py pre-commit`. Režim `all` je určen pro čistý CI klon bez lokálních soukromých tagů.
- Pravidla hlídají mimo jiné e-maily, cesty k domovským adresářům, telefony s předvolbou ČR/SR, vybrané osobní a bankovní identifikátory, přístupové údaje v URL a určité zmínky o účtech a relacích. K tomu se používá Gitleaks. Nové binární soubory, LFS, odkazy a submoduly vyžadují zvláštní revizi. Limit jednoho objektu je 8 MiB a celé dávky 128 MiB.
- Dříve prověřené verze několika dokumentů a jednoho testu mají úzkou výjimku pouze na historické formulace a ID relací. U souborů přidaných do indexu se neuplatní. Nezahrnuje adresy ani klíče.
- Při chybě výpis obsahuje druh nálezu, identifikátor objektu a případně řádek. Soubor v indexu dohledáš lokálně přes `git ls-files --stage`, starší objekt přes `git rev-list --objects HEAD`. Výpisy nepublikuj. Skutečný zveřejněný klíč ihned zneplatni. O odstranění starých osobních údajů z PR a cache lze [požádat GitHub](https://docs.github.com/en/authentication/keeping-your-account-and-data-secure/removing-sensitive-data-from-a-repository).

## GitHub Actions a vydání

1. Po lokální kontrole začleň workflow `Privacy` do výchozí větve. První PR používá zaváděnou verzi pravidel. Následující PR kontroluje skript z cílové větve. Při prvním nasazení zkontroluj změny v `tools/` a `.github/workflows/` ručně. Chraň je i nadále nezávislou revizí.
2. Po prvním úspěšném běhu vyber v Settings → Rules → Rulesets pro výchozí větev povinnou kontrolu `privacy` z GitHub Actions. Omez výjimky a přímé zápisy podle práv týmu. Ověř v testovacím PR, že selhání brání sloučení. Nechej zapnuté Secret scanning a Push protection.
3. Workflow kontroluje push, PR včetně názvu a popisu a merge queue. V pondělí a při ručním spuštění kontroluje také veřejné větve a tagy stažené do čistého klonu. Skryté reference starých PR, komentáře, dřívější logy a externí úložiště vyžadují samostatný audit.
4. Před vydáním Windows spusť instalaci kontrol. `installer/release.ps1` ověří historii, vlastní sestavení v publikovaném EXE a poznámky před vytvořením vydání. Je-li třeba, předej `-Python` s cestou k interpretu. Workflow pro macOS kontroluje historii a čte vlastní sestavení a konfiguraci z obou připojených DMG před uploadem.

Lokální hooky lze obejít a veřejná CI běží až po přenosu. Automatická kontrola nepokrývá všechen přirozený jazyk, každou reprezentaci dat ani kompletní obsah knihoven třetích stran. Před zveřejněním čti zejména citace z konverzací, screenshoty a údaje o zákaznících, účtech a jiných projektech.
