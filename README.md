# Korvatunturin mysteeri – kadonneen joulureen arvoitus

C#- ja .NET 10 -Discord-botti joulukalenterimysteeriin. Joulupukin pääreki JR-01 katoaa lukitusta säilytyshallista. Hallin sivupaikoilla on useita käyttövalmiita vararekiä. Paikalle jätetty nimetön viesti pyytää lukemaan liitteen 4. Tarinassa on 24 luukkua, kuusi kuulusteltavaa hahmoa, kaksi tutkittavaa aluetta ja todistearkisto. Pelaajat voivat verrata lausuntoja, jakaa havaintoja ja esittää yhteisen ratkaisun kyselykanavalla. Ratkaisun voi päätellä ennen aattoa.

| Komento | Mitä se tekee |
| --- | --- |
| `/mysteeri kysy` | Käytetään kyselykanavalla. Puhuteltu tai `lähde`-kentästä valittu hahmo vastaa itse. Ilman puhuttelua tai lähdevalintaa botti hakee kaikista lähteistä. |

Kysy esimerkiksi *”Mitä hallista löytyi?”* tai *”Noki, milloin huomasit reen kadonneen?”* Jälkimmäiseen vastaa Noki omien tietojensa perusteella. Hän voi kertoa, ettei tiedä asiasta. `lähde`-kentällä voi myös valita hahmon tai paikan. Jos puhuttelet useampaa hahmoa, valitse kuka heistä vastaa. Täsmällinen tutkimuspyyntö voi paljastaa vihjeen ennen sen luukkua. Botti näyttää kysymyksen vastauksensa alussa ja lisää **Lähde**-riville valitun lähteen tai puhutellun hahmon nimen.

Jokaiselle hahmolle on määritelty perustiedot olinpaikasta, omista havainnoista, seuraavista toimista, katoamisilmoituksen saamisesta, hallin pääsystä ja siitä, miten hän voi auttaa. Kokeile esimerkiksi *”Ruuvi, pääsetkö halliin?”* tai *”Havu, miten voit auttaa?”* Tarkempaa tapahtuma-aikaa voi kysyä erikseen. Aineisto ei määrittele kaikille hahmoille tarkkaa alibia.

Kartassa näkyvät tilat löytyvät `/mysteeri kysy` -komennon `lähde`-kentästä. Valitse esimerkiksi **Porotalli** ja kysy *”Ovatko kaikki porot tallella?”* tai **Tekninen osasto** ja kysy *”Mitä työpöydillä näkyy?”* Tilassa voi aloittaa yleiskuvasta tai tutkia nimettyä esinettä tai asiakirjaa. Pelaajat pitävät itse kirjaa löydöistään.

## Käynnistys

1. Luo sovellus [Discord Developer Portalissa](https://discord.com/developers/applications) ja kopioi sen botin token **Bot**-sivulta. Valitse **Installation**-kohdassa **Guild Install** ja lisää `bot` sekä `applications.commands`. Asenna sovellus palvelimelle Discordin asennuslinkillä. Anna botille julkaisu- ja kyselykanavalla **View Channel**- ja **Send Messages** -oikeudet. Jätä **Interactions Endpoint URL** tyhjäksi, koska botti vastaanottaa komennot Discordin Gatewayn kautta.
2. Ota Discordissa kehittäjätila käyttöön ja kopioi palvelimen sekä julkaisu- ja kyselykanavan tunnisteet. Luo myös [OpenAI API -avain](https://platform.openai.com/api-keys) projektiin, jossa API-käyttö on käytössä.
3. Kopioi asetuspohja ja täytä `DISCORD_TOKEN`, `DISCORD_GUILD_ID` ja `OPENAI_API_KEY`. Aseta julkaisukanavan tunniste kenttään `DISCORD_PUBLICATION_CHANNEL_ID` ja kyselykanavan tunniste kenttään `DISCORD_QUESTION_CHANNEL_ID`. Vanha `DISCORD_CHANNEL_ID` toimii oletuksena niille kanava-asetuksille, jotka jätetään tyhjiksi. Aseta halutessasi `CALENDAR_YEAR` tai käytä oletusta 2026.

   ```sh
   cp .env.example .env
   ```

4. Lataa asetukset ja käynnistä botti projektikansiossa. Nämä komennot toimivat macOS:n ja Linuxin bash- ja zsh-kuorissa.

   ```sh
   set -a
   source ./.env
   set +a
   dotnet run --configuration Release
   ```

Botti rekisteröi `/mysteeri`-komennon määritetylle palvelimelle käynnistyessään. Botti lähettää alkutiedon kerran julkaisukanavalle 1. joulukuuta tai ensimmäisellä käynnistyskerralla sen jälkeen pelikauden aikana. Botti julkaisee päivän luukun julkaisukanavalle 1.–24. joulukuuta klo 19.00 Helsingin aikaa. Jos botti käynnistyy myöhemmin samana iltana, se lähettää vielä julkaisemattoman päivän luukun. Aiemmat luukut löytyvät julkaisukanavan viestihistoriasta. Pelaajat esittävät kysymykset kyselykanavalla komennolla `/mysteeri kysy`. Esikatselutilassa (`PREVIEW_DAY`) automaattijulkaisu on pois päältä.

## Botin sisäinen tutkintamuisti

Botti tallentaa paljastuneet havainnot JSON-muodossa Discord-palvelinta ja kalenterivuotta kohti. Hahmon vastauksesta tallentuvat vain ne yksittäiset havainnot, jotka hän kertoi. Merkintään tallennetaan havainnon tunniste ja sen paljastaneen vihjeen tunniste sekä havainnon teksti. Aiempi havainto voi auttaa jatkokysymyksessä avaamatta saman vihjeen muita tietoja. Luukkujen avautumisajat määräytyvät päivämäärän perusteella.

Jokaisella pelaajalla on kolme onnistunutta `/mysteeri kysy` -vastausta päivässä. Uusi kiintiö alkaa klo 5.00 Helsingin aikaa. Esimerkiksi klo 4.59 lähetetty kysymys kuuluu vielä edelliseen kiintiöön, vaikka botti vastaisi vasta viiden jälkeen. Kiintiö kuluu, kun Discord vastaanottaa varsinaisen vastauksen. Käytetyt kysymykset tallentuvat tiedostoon `investigation-<palvelintunnus>-<vuosi>.questions.json` pelaajatunnisteen tiivisteellä ja onnistuneen komennon tunnisteella. Kysymystekstejä ei tallenneta. Automaattisesti julkaistut luukut tallentuvat `.published.json`-tiedostoon ja alkutiedon julkaisukanava `.introduction.json`-tiedostoon. Esikatselulla on erillinen kysymyskiintiö.

Tallennustiedosto on oletuksena `data/investigation-<palvelintunnus>-<vuosi>.json` botin työkansiossa. Käynnistä botti samasta työkansiosta tai aseta `MYSTERY_DATA_DIR` käyttämään pysyvän kansion absoluuttista polkua. Jos botti ajetaan kontissa, liitä tallennuskansio pysyvään taltioon. Varmuuskopioi JSON-tiedosto siirtäessäsi botin toiselle koneelle. Kun `PREVIEW_DAY` on käytössä, löydöt tallentuvat erilliseen `-preview.json`-tiedostoon.

Ratkaisun kannalta merkityksettömät kysymykset kuuluvat peliin. Botti käyttää kirjoitettua vastausta tukevaa tietoa, jos sitä löytyy. Muuten se voi keksiä arkisen yksityiskohdan lennosta. Kysy esimerkiksi *”Vilho, millaisista piparkakuista pidät?”* tai *”Miten Korvatunturilla tavallisesti koristellaan joulukuusi?”* Hahmoille voi myös jutella, esimerkiksi *”Noki, miten menee?”* Nimeä hahmo tai tila tai valitse se `lähde`-kentästä. Yleisiin kylän arkea koskeviin kysymyksiin voi vastata Korvatunturi. Katoamiseen, alibeihin ja johtolankoihin vastataan tarinan aineiston pohjalta.

Ensimmäinen keksitty yksityiskohta tallentuu lähteen ja aiheen mukaan `investigation-<palvelintunnus>-<vuosi>.everyday.json`-tiedostoon. Sama sisältö toimii myös eri sanoin esitetyssä kysymyksessä tai uudelleenkäynnistyksen jälkeen. Esikatselulla on oma `-preview.everyday.json`-tiedostonsa. Pidä nämä tiedostot muiden tallennustiedostojen mukana, kun siirrät botin.

Botti voi täydentää tarinassa jo tunnetun tapahtuman tai esineen yksityiskohtaa. Kysy esimerkiksi *”Kaneli, mistä käsin osallistuit etäkokoukseen?”* Osallistumispaikka syntyy kysyttäessä ja tallentuu jatkokysymyksiä varten. Itse osallistuminen, tapahtuman kulku ja vihjeiden paljastusehdot määräytyvät tarinan perusteella.

Jos kysymyksen alkuperäinen muoto ei löydä vihjettä, botti voi tarkistaa vastaavan sanamuodon. Hakuehdossa vaadittu numeerinen termi, kuten huonetunnus, tarkistetaan aina pelaajan omasta kysymyksestä. Jos hahmorepliikin muodostus epäonnistuu, botti voi käyttää jo vihjehaussa poimittua ja aineistoon verrattua suoraa lainausta. Jos vain osa havainnosta näytetään, tallennus avaa jatkokysymyksille vain näytetyn katkelman.

## Kokeilu ja tarinan muokkaus

- `dotnet run -- --preview` näyttää aloituksen ja ensimmäisen luukun paikallisesti ilman tunnuksia.
- Jos kuulustelu keskeytyy tekniseen häiriöön, etsi botin päätteestä rivi `Kysymyksen luokittelu epäonnistui`. Kun asetukset on ladattu, `dotnet run -- --check-openai` testaa samalla mallilla yhden kysymyksen ilman Discord-yhteyttä ja tulostaa mahdollisen API-virheen syyn.
- Aseta erillisellä testipalvelimella `.env`-tiedostoon esimerkiksi `PREVIEW_DAY=6`, lataa asetukset uudelleen ja käynnistä. Tyhjennä asetus ennen pelin alkua.
- Muokkaa `tarina.json`-tiedostossa luukkuja, lähteitä ja vastauksia. Tiedosto sisältää juonipaljastuksia, joten pidä se pelin järjestäjillä. Vihje tulee normaalisti käyttöön oman luukkunsa päivänä. `searchTerms` voi tuoda vihjeen saataville aiemmin, kun kysymys osuu vähintään yhteen hakusanaan jokaisessa hakusanaryhmässä. `requiresSearch` vaatii täsmällisen kysymyksen, kunnes yhteisö on löytänyt vihjeen. `topic` kuvaa kysymykset, joihin pelaajalle näkyvä `text` vastaa. Käynnistä botti uudelleen muutosten jälkeen.
- `tarina.json` sisältää hahmojen puhetavan (`voice`), vihjeiden aukeamisehdot ja aiheittain ryhmitellyt havainnot (`evidence`). Havainnolla on pysyvä `id`, tieto (`text`), tiedon laji (`kind`) ja lähdevihjeet (`from`). Lisää samaan `from`-listaan vain vihjeitä, jotka kukin yksin tukevat havaintoa. Säilytä havainnon ja vihjeen tunnisteet, kun muokkaat tekstiä.
- Hahmon vihjeen `basicQuestion` voi olla `where`, `saw`, `next`, `heard`, `help` tai `access`. Tunniste ohjaa lyhyen peruskysymyksen saatavilla olevaan vihjeeseen. Se ei ohita luukun tai hakusanojen ehtoja. Muiden muotoilujen ja yksityiskohtaisten kysymysten vihjeet haetaan normaalisti.
- `storyUse: "background"` merkitsee arkista taustatietoa ja `storyUse: "sideLead"` sivuhavaintoa. Botti voi vastata niistä, kun pelaaja kysyy aiheesta. Tunnisteita ei näytetä pelissä. Sivuhavainnon selityksen saa rajata täsmällisiin jatkokysymyksiin `searchTerms`- ja `requiresSearch`-kentillä.
- `details` määrittää vihjeen sallitut täydennykset. `anchorFact` viittaa kirjoitettuun havaintoon, jonka on oltava kyseiselle lähteelle saatavilla. `topic` kertoo täydennettävän aiheen ja `guidance` määrittää sen rajat. `pattern` rajaa hyväksytyn ilmauksen, joka lisätään `template`-virkkeen kohtaan `{0}`. Pysyvät tunnisteet yhdistävät tallennetun yksityiskohdan samaan aiheeseen myös myöhemmin.
- Botti etsii saatavilla olevista tarinatiedoista kysymykseen sopivat havainnot. Se muotoilee niiden pohjalta vastauksen joka kerta erikseen myös paikkojen ja arkiston kohdalla. Hahmo vastaa omalla puhetavallaan. Havainnon `when` kertoo ajankohdan tai sen tarkkuuden, jos se tiedetään. Hahmo voi tervehtiä ilman vihjeitä. Luukun 24 ratkaisua ei lähetetä mallille.
- Hahmojen vastauksia verrataan tässä pelissä jo käytettyihin muotoiluihin. Välimerkkien, kirjainkoon tai välilyöntien vaihtaminen ei riitä. Jos uutta vastausta ei saada, botti antaa lyhyen ilmoituksen. Pidä myös `investigation-<palvelintunnus>-<vuosi>.replies.json` tallessa, jotta toistotarkistus säilyy uudelleenkäynnistyksissä. Esikatselulla on oma tiedostonsa.
