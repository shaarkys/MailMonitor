# Předávání nových zpráv AI agentům: plán

Stav k 30. 12. 2026. Výjimka ze specifikace je schválená a společný základ (B1) i napojení Dota (B2) jsou v aplikaci. Aplikace byla 30. 12. 2026 vyzkoušena se skutečným Dotem na ukázkové poště. Vychází ze zadání vlastníka a z dokumentace výrobců.

## 1. Závěr

- **Jde to.** MailMonitor může podle pravidla a účtu upozornit agenta a ten provede akci, kterou v něm máte připravenou.
- **Začít Dotem, pak Claude.** Dot je hlavní cíl. Claude má jednodušší rozhraní, ale zpráva se mu musí poslat rovnou.
- **Propojení s Dotem na vašem účtu Plus funguje** (30. 12. 2026): ChatGPT si přes tunel načetl nástroj i události a Dot přečetl správný kód. Po události (A2) si Dot případ přečetl a vrátil správný kód, jakmile bylo u tunelu zrušené omezení IP adres. Další dvě události přečetl do půl minuty, [návod](../../prototypes/mcp-events/README.md).
- **Výjimka je schválená.** Specifikace (§19) od 30. 12. 2026 dovoluje dobrovolné předání vybraných zpráv, viz [ADR 0023](../adr/0023-handing-messages-to-agents.md).

## 2. Jak by to fungovalo

1. Přijde nová zpráva a vyhoví aktivnímu pravidlu.
2. MailMonitor zkontroluje, že předávání je povolené pro účet **i** pro pravidlo.
3. Vytvoří případ s náhodným číslem a pošle agentovi upozornění.
4. Agent si případ přečte, nebo ho dostane rovnou (Claude), a provede připravenou akci.
5. Případ po omezené době vyprší. V historii zůstane, kdy, kam a které pravidlo ho poslalo, ne obsah.

V editoru pravidel je část **Předat agentovi** s výběrem cíle, například:

| Pravidlo | Účet | Cíl |
| --- | --- | --- |
| Předmět obsahuje „diagnostický report“ | Homey | Dot, profil Návrh odpovědi |
| Odesílatel je bezpečnostní služba | Osobní | Dot, profil Kontrola bezpečnosti |
| Faktury | Firma | nepředávat |

## 3. Kam lze zprávy předávat

| Cíl | Jak se spustí | Co potřebujete | Hodnocení |
| --- | --- | --- | --- |
| **ChatGPT Dot** | Podepsané upozornění (MCP Events), zprávu si Dot přečte přes tunel OpenAI | Plus ([Dots se v EU zpřístupňují postupně](https://learn.chatgpt.com/docs/dots)), tunel a klíč OpenAI Platform | **1. cíl**, čtení i reakce na událost ověřeny |
| **Claude, úloha v cloudu** | [Volání adresy úlohy](https://platform.claude.com/docs/en/api/claude-code/routines-fire) s jejím klíčem | Claude Pro nebo vyšší; nejvýš 30 spuštění úlohy za hodinu | **2. cíl**, rozhraní je experimentální |
| **Vlastní adresa** (n8n, Make, Home Assistant) | Podepsané volání podle [Standard Webhooks](https://github.com/standard-webhooks/standard-webhooks) | Vlastní službu | **3. cíl**, nejjednodušší a nezávislý na výrobci AI |
| Claude Duet | Zatím nijak: zvenku ho spustit nelze | V EU jen čekací listina ([dostupnost](https://claude.com/resources/articles/claude-duet-waitlist-lifted)) | Sledovat |
| Claude Code na počítači | [Události MCP](https://code.claude.com/docs/en/mcp#mcp-events) | Claude Pro nebo vyšší a otevřený terminál | Později: beta, po 20 reakcích bez vaší zprávy přestane reagovat |
| ChatGPT Workspace Agents | [Volání API](https://developers.openai.com/workspace-agents/trigger-runs) | Podle dostupných údajů firemní tarif | Ne, máte Plus |
| Gemini | Obecný spouštěč zvenku jsem nenašel | | Ne |

Události MCP jsou dnes schválené [rozšíření standardu](https://github.com/modelcontextprotocol/modelcontextprotocol/blob/main/seps/3415-events-extension.md)
a podporují je OpenAI i Anthropic. OpenAI ale stále popisuje starší návrh, takže se formát může ještě změnit.

**Rozdíl mezi Dotem a Claude:** Dot dostane jen číslo případu a text si vyžádá z vašeho počítače. Úloha Claude v cloudu na váš
počítač nevidí, povolený text se jí proto musí poslat rovnou.

## 4. Co půjde a co ne

| Půjde | Nepůjde nebo nedoporučuji |
| --- | --- |
| Vybrat zprávy podle pravidla, účtu a cíle | Reagovat při vypnutém počítači nebo MailMonitoru. Zprávy přijaté po zapnutí se předají, pokud je pravidlo vyhodnotí jako nové. |
| Pošta z POP3 i IMAP bez konektoru u výrobce AI | Zaručit, že agent akci provede právě jednou nebo správně |
| Předat jen odesílatele a předmět, nebo i prostý text | Přílohy, HTML, obrázky a celá schránka |
| Náhled předávaných údajů předem | Psaní, odesílání, přesun a mazání pošty agentem |
| Kdykoli vypnout: celkově, pro účet nebo pro pravidlo | Spouštět z pravidel programy na počítači; specifikace to zakazuje (§12) |

Výsledek uvidíte v Dotovi nebo v Claude, ne v MailMonitoru.

## 5. Bezpečnost a soukromí

- **Výchozí stav:** vypnuto. Bez zapnutí se nezmění chování ani síťový provoz aplikace.
- **Dvojí souhlas:** účet a pravidlo. Po změně pravidla, účtu nebo cíle se souhlas musí potvrdit znovu. Import ani kopie pravidla ho nepřenese.
- **Podvodné pokyny v mailu:** zpráva se předává jako nedůvěryhodná data. Úplně tomu zabránit nelze, proto má mít agent jen nezbytná oprávnění. V úloze Claude odeberte nepotřebné konektory, protože se přidávají všechny.
- **Skrytí citlivých údajů:** hesla a kódy se před odesláním odstraní, ale ani to nezaručí, že text nic citlivého neobsahuje.
- **Přihlašovací údaje:** hesla k poště zůstanou v MailMonitoru. Klíče cílů budou v úložišti chráněném Windows.
- **Účty přihlášené přes Google:** pravidla Google omezují předávání dat z Gmailu dalším stranám. Dokud to nebude vyjasněné, zůstanou z předávání vyřazené. Gmail s heslem aplikace povolit jde, rozhodnutí vlastníka z 30. 12. 2026.
- **Firemní pošta:** jen se souhlasem firmy.

## 6. Postup

| Krok | Obsah | Náročnost | Podmínka |
| --- | --- | --- | --- |
| A1 | Server s vymyšlenými daty: pozná ChatGPT nástroj i událost? | **Splněno** 30. 12. 2026 | |
| A2 | Odběr událostí a automatické probuzení Dota | **Splněno** 30. 12. 2026 po zrušení omezení IP u tunelu. Dva případy odeslané ještě s omezením si Dot už nedočetl | |
| B0 | Změna specifikace §19, popis soukromí, architektonické rozhodnutí | **Hotovo** | |
| B1 | Společný základ: volba u pravidla, souhlasy, fronta, historie, náhled | **Hotovo**, vyzkoušet jde v ukázkovém režimu | |
| B2 | Dot v aplikaci | **Hotovo v kódu** včetně automatického spouštění tunelu, zbývá zkouška aplikace se skutečným Dotem | A2 a B1 |
| B3 | Claude v cloudu a vlastní adresa | Malá až střední | B1 |

B1 a B3 nezávisí na Dotovi. Kdyby zkouška A2 nevyšla, dá se pokračovat s Claude a vlastní adresou.

## 7. Připomínky k zadání od ChatGPT

Zadání je dobré a držím se ho. Upřesnění:

- **Knihovna:** `rmcp` 3.17.1 události přenese bez vlastního adaptéru, ověřeno testy na skutečném JSONu.
- **Připojení:** v ChatGPT zvolte tunel bez ověření. Vlastní heslo ani API klíč ChatGPT serveru poslat neumí, doplní ho tunel.
- **Synology:** pro zkoušku není potřeba.
- **Jen pro Dota:** zadání B počítá pouze s ním. Navrhuji společný základ, na který se napojí i Claude a další cíle.
- **Část C** (AI přímo v aplikaci přes předplatné) nedoporučuji. Nejde o Dota, nepoužije jeho připravené akce a ze zákazu AI by vyžadovala mnohem širší výjimku.

## 8. Rozhodnutí

1. **Výjimka ze specifikace §19:** schválena 30. 12. 2026.
2. **Rozsah údajů:** odesílatel, předmět a čas přijetí. Předávání textu není v aplikaci; přidání by potřebovalo nové rozhodnutí a vlastní souhlas u pravidla.
3. **Pořadí:** po základu Dot, pokud projde A2, jinak Claude.
4. **Tunel:** spouští ho sám MailMonitor, klíč OpenAI je v úložišti hesel. Program tunelu si uživatel stáhne a vybere (schváleno 30. 12. 2026).
