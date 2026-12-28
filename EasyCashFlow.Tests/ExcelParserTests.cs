using EasyCashFlow.Models;
using EasyCashFlow.Services;
using Xunit;

namespace EasyCashFlow.Tests;

public class ExcelParserTests
{
    [Theory]
    [InlineData("1.234,56", 1234.56)]
    [InlineData("-1234.56", -1234.56)]
    [InlineData("€ 45,20", 45.20)]
    [InlineData("EUR 1.000", 1000)]
    [InlineData("45,20-", -45.20)]
    [InlineData("(99,95)", -99.95)]
    [InlineData("+10,50", 10.50)]
    [InlineData("1,234.56", 1234.56)]
    public void LeggiImporto_RiconosceFormatiItalianiEInglesi(string testo, decimal atteso)
    {
        Assert.Equal(atteso, ExcelParser.LeggiImporto(testo));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]
    [InlineData("EUR")]
    public void LeggiImporto_RestituisceNullSeNonValido(string testo)
    {
        Assert.Null(ExcelParser.LeggiImporto(testo));
    }

    [Theory]
    [InlineData("07/11/2026", 2026, 11, 7)]
    [InlineData("7/11/26", 2026, 11, 7)]
    [InlineData("2026-11-07", 2026, 11, 7)]
    [InlineData("20261107", 2026, 11, 7)]
    [InlineData("07.11.2026", 2026, 11, 7)]
    [InlineData("07 novembre 2026", 2026, 11, 7)]
    [InlineData("7 nov 2026", 2026, 11, 7)]
    public void LeggiData_RiconosceFormatiNumericiEInLettere(string testo, int anno, int mese, int giorno)
    {
        Assert.Equal(new DateOnly(anno, mese, giorno), ExcelParser.LeggiData(testo));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Totale")]
    [InlineData("31/02/2026")]
    [InlineData("01/01/1980")]
    public void LeggiData_RestituisceNullSeNonValida(string testo)
    {
        Assert.Null(ExcelParser.LeggiData(testo));
    }

    [Theory]
    [InlineData("", "COMMISSIONI SU BONIFICO", -1.50, "16XL")]
    [InlineData("", "CANONE CARTA DI DEBITO", -12.00, "66XL")]
    [InlineData("", "PAGAMENTO CARTA DI CREDITO", -450.00, "45XL")]
    [InlineData("", "ACQUISTO ONLINE LIBRERIA", -25.00, "43XL")]
    [InlineData("", "PAGAMENTO POS SUPERMERCATO", -62.40, "43XL")]
    [InlineData("", "ACCREDITO STIPENDIO NOVEMBRE", 2100.00, "27XL")]
    [InlineData("", "GIROCONTO VERSO CONTO RISPARMIO", -500.00, "34XL")]
    [InlineData("", "BONIFICO RICEVUTO DA MARIO", 300.00, "48XL")]
    [InlineData("", "BONIFICO SEPA AFFITTO", -800.00, "26XL")]
    [InlineData("", "SOTTOSCRIZIONE PAC MENSILE", -200.00, "83XL")]
    [InlineData("", "RISCATTO QUOTE FONDO", 1000.00, "ZHXL")]
    [InlineData("", "ACQUISTO BTP VALORE", -5000.00, "70XL")]
    [InlineData("", "PEDAGGIO AUTOSTRADA", -14.20, "50XL")]
    [InlineData("", "MOVIMENTO GENERICO SENZA PAROLE CHIAVE", -10.00, "00XL")]
    public void Causale_ApplicaLeRegoleNellOrdineCorretto(string testoCausale, string descrizione, decimal importo, string atteso)
    {
        Assert.Equal(atteso, ExcelParser.Causale(testoCausale, descrizione, importo));
    }

    [Fact]
    public void CausaliImparate_TrovaEsattaEPerPrimeQuattroParole()
    {
        var imparate = new CausaliImparate(new Dictionary<string, string>
        {
            [ExcelParser.ChiaveDescrizione("ADDEBITO SDD ACQUEDOTTO COMUNALE 12345")] = "11XL"
        });

        Assert.Equal("11XL", imparate.Cerca("ADDEBITO SDD ACQUEDOTTO COMUNALE 99999"));
        Assert.Equal("11XL", imparate.Cerca("Addebito SDD Acquedotto Comunale fattura novembre"));
        Assert.Null(imparate.Cerca("PAGAMENTO COMPLETAMENTE DIVERSO"));
    }

    [Fact]
    public void TrovaIntestazioniEProponi_RiconosceTabellaConRigheDiTitolo()
    {
        var tabella = new TabellaExcel(
        [
            ["Estratto conto bancario"],
            ["Data", "Data valuta", "Descrizione", "Importo", "Saldo"],
            ["03/11/2026", "03/11/2026", "PAGAMENTO POS BAR", "-5,00", "995,00"],
            ["01/11/2026", "01/11/2026", "ACCREDITO STIPENDIO", "1000,00", "1000,00"]
        ], "csv");

        var rigaIntestazioni = ExcelParser.TrovaIntestazioni(tabella);
        Assert.Equal(1, rigaIntestazioni);

        var abbinamento = ExcelParser.Proponi(tabella, rigaIntestazioni);
        Assert.True(abbinamento.Completo);
        Assert.Equal([0], abbinamento.Di(CampoExcel.DataContabile));
        Assert.Equal([1], abbinamento.Di(CampoExcel.DataValuta));
        Assert.Equal([2], abbinamento.Di(CampoExcel.Descrizione));
        Assert.Equal([3], abbinamento.Di(CampoExcel.Importo));
        Assert.Equal([4], abbinamento.Di(CampoExcel.Saldo));
    }

    [Fact]
    public void Leggi_OrdinaMovimentiGeneraRiferimentiStabiliERicavaSaldi()
    {
        var tabella = new TabellaExcel(
        [
            ["Data", "Descrizione", "Importo", "Saldo"],
            ["03/11/2026", "PAGAMENTO POS BAR", "-5,00", "995,00"],
            ["01/11/2026", "ACCREDITO STIPENDIO", "1000,00", "1000,00"],
            ["01/11/2026", "ACCREDITO STIPENDIO", "1000,00", "2000,00"]
        ], "csv");

        var conto = new ContoCorrente("0542811101000000123456", "IT60X0542811101000000123456", "05428", "EUR", "Conto test");
        var abbinamento = ExcelParser.Proponi(tabella, 0);
        var richiesta = new RichiestaExcel(tabella, abbinamento, conto, ContoNuovo: true, SaldoFinale: null);

        var primo = ExcelParser.Leggi(richiesta);
        var secondo = ExcelParser.Leggi(richiesta);

        Assert.Equal(3, primo.Movimenti.Count);
        Assert.Empty(primo.Scartati);
        // Riferimenti deterministici tra due letture dello stesso file
        Assert.Equal(primo.Movimenti.Select(m => m.Riferimento), secondo.Movimenti.Select(m => m.Riferimento));
        // Due movimenti identici lo stesso giorno ottengono riferimenti diversi
        Assert.Equal(3, primo.Movimenti.Select(m => m.Riferimento).Distinct().Count());
        // Tutti iniziano con il suffisso XL
        Assert.All(primo.Movimenti, m => Assert.StartsWith(ExcelParser.SuffissoCausale, m.Riferimento));
        // Il file era decrescente: viene riordinato dal più vecchio al più recente
        Assert.Equal(new DateOnly(2026, 11, 1), primo.Movimenti[0].DataContabile);
        Assert.Equal(new DateOnly(2026, 11, 3), primo.Movimenti[^1].DataContabile);
    }

    [Fact]
    public void Leggi_SenzaColonnaSaldo_RicavaSaldiAllIndietroDalSaldoFinale()
    {
        var tabella = new TabellaExcel(
        [
            ["Data", "Descrizione", "Importo"],
            ["01/11/2026", "ACCREDITO STIPENDIO", "1000,00"],
            ["02/11/2026", "PAGAMENTO POS BAR", "-50,00"]
        ], "csv");

        var conto = new ContoCorrente("0542811101000000123456", "IT60X0542811101000000123456", "05428", "EUR", "Conto test");
        var abbinamento = ExcelParser.Proponi(tabella, 0);
        var richiesta = new RichiestaExcel(tabella, abbinamento, conto, ContoNuovo: true, SaldoFinale: 1950m);

        var risultato = ExcelParser.Leggi(richiesta);

        Assert.Equal(2, risultato.Saldi.Count);
        Assert.Equal(new SaldoGiornaliero(conto.Codice, new(2026, 11, 1), 1000m, 2000m), risultato.Saldi[0]);
        Assert.Equal(new SaldoGiornaliero(conto.Codice, new(2026, 11, 2), 2000m, 1950m), risultato.Saldi[1]);
    }
}
