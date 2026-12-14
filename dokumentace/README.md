# dokumentace/ — registr projektu agent-factory

Soubory pro Claude a pro majitele. Založeno 19. 11. 2026 podle vzoru
dokumentace z jiných projektů. Platí
pravidlo „Každý projekt po pushi musí updatovat dokumentaci“: registr se mění ve stejné
změně jako věc, kterou popisuje.

## Co je kde

| soubor | obsah |
|---|---|
| [soukromi.md](soukromi.md) | instalace Git hooků, povinná kontrola v CI a kontrola balíčků před vydáním |
| [stav.md](stav.md) | aktuální stav: co funguje, co visí na majiteli, otevřené technické položky |
| [rozhodnuti.md](rozhodnuti.md) | registr rozhodnutí s datem a důvodem — přijatá, **odmítnutá i odložená**; jedna řádka a odkaz do `CLAUDE.md` |
| [reporty.md](reporty.md) | recenze, audity a měření s verdiktem po bodech |

**Na začátku sezení:** `stav.md`.

## Pravidla

1. **Stejná změna.** Registr se mění ve stejném commitu jako věc, kterou popisuje; žádný push bez toho.
2. **Žádné duplikáty `CLAUDE.md`.** Rozhodnutí má tady jednu datovanou řádku a odkaz na sekci se zdůvodněním.
3. **Datum u všeho.** `2026-11-19` v tabulkách, `19. 11. 2026` v textu.
4. **Odmítnuté a odložené taky**, s důvodem; odložené s podmínkou návratu.
5. **Stav se měří, nepamatuje.** Co nešlo ověřit, je tak označené.
