using System.IO;
using System.Text;
using EasyCashFlow.Models;
using EasyCashFlow.Services;
using Xunit;

namespace EasyCashFlow.Tests;

public class CbiParserTests
{
    [Fact]
    public void Leggi_EsempioTxt_ImportaDueContiSenzaAvvisiNeScarti()
    {
        var parser = new CbiParser(new LogService());
        var righe = File.ReadLines(DatiSuDiscoFixture.PercorsoEsempio("esempio-cbi-due-conti.txt"), Encoding.UTF8);

        var risultato = parser.Leggi(righe);

        Assert.Equal(2, risultato.Conti.Count);
        Assert.NotEmpty(risultato.Movimenti);
        Assert.NotEmpty(risultato.Saldi);
        Assert.Empty(risultato.Scartati);
        Assert.Empty(risultato.Avvisi);
        Assert.True(risultato.FuoriPeriodo is null || risultato.FuoriPeriodo.Count == 0);
        Assert.All(risultato.Conti, c => Assert.Null(CbiParser.ErroreIbanDelConto(c.Iban, c.Codice)));
    }

    [Fact]
    public void Parita_TxtEXml_ProduconoGliStessiContiMovimentiESaldi()
    {
        var log = new LogService();
        var daTxt = new CbiParser(log).Leggi(
            File.ReadLines(DatiSuDiscoFixture.PercorsoEsempio("esempio-cbi-due-conti.txt"), Encoding.UTF8));

        using var flussoXml = File.OpenRead(DatiSuDiscoFixture.PercorsoEsempio("esempio-cbi-due-conti.xml"));
        var daXml = new CbiXmlParser(log).Leggi(flussoXml);

        Assert.Equal(
            daTxt.Conti.Select(c => (c.Codice, c.Iban, c.Abi, c.Divisa)).OrderBy(c => c.Codice),
            daXml.Conti.Select(c => (c.Codice, c.Iban, c.Abi, c.Divisa)).OrderBy(c => c.Codice));

        var movTxt = daTxt.Movimenti
            .Select(m => (m.Chiave, m.DataValuta, m.Causale))
            .OrderBy(m => m.Chiave.Conto)
            .ThenBy(m => m.Chiave.DataContabile)
            .ThenBy(m => m.Chiave.Riferimento)
            .ThenBy(m => m.Chiave.Importo)
            .ToList();

        var movXml = daXml.Movimenti
            .Select(m => (m.Chiave, m.DataValuta, m.Causale))
            .OrderBy(m => m.Chiave.Conto)
            .ThenBy(m => m.Chiave.DataContabile)
            .ThenBy(m => m.Chiave.Riferimento)
            .ThenBy(m => m.Chiave.Importo)
            .ToList();

        Assert.Equal(movTxt, movXml);

        // Il file .xml di esempio omette le giornate senza movimenti: tutti i saldi in comune devono coincidere,
        // e ogni giornata presente solo nel .txt deve avere saldo iniziale uguale al finale.
        var saldiTxt = daTxt.Saldi.ToDictionary(s => (s.Conto, s.Data));
        var saldiXml = daXml.Saldi.ToDictionary(s => (s.Conto, s.Data));
        Assert.NotEmpty(saldiXml);
        foreach (var (chiave, saldoXml) in saldiXml)
        {
            Assert.True(saldiTxt.TryGetValue(chiave, out var saldoTxt), $"Saldo mancante nel .txt per {chiave}");
            Assert.Equal(saldoTxt, saldoXml);
        }
        var soloNelTxt = saldiTxt.Keys.Except(saldiXml.Keys).Select(k => saldiTxt[k]).ToList();
        Assert.All(soloNelTxt, s => Assert.Equal(s.SaldoIniziale, s.SaldoFinale));
    }

    [Fact]
    public void Leggi_FileSenzaTestaRH_LanciaFileNonCbiException()
    {
        var parser = new CbiParser(new LogService());
        string[] righe = ["%PDF-1.7", "non e un export cbi"];

        Assert.Throws<FileNonCbiException>(() => parser.Leggi(righe));
    }

    [Fact]
    public void Leggi_RigaPiuLungaDi120Caratteri_LanciaFileNonCbiException()
    {
        var parser = new CbiParser(new LogService());
        var rigaTroppoLunga = " RH" + new string(' ', 118); // 121 caratteri

        Assert.Throws<FileNonCbiException>(() => parser.Leggi([rigaTroppoLunga]));
    }

    [Fact]
    public void IbanDalCodice_CalcolaIbanItalianoValidoERifiutaCodiceEstero()
    {
        // Esempio di IBAN italiano pubblico: IT60X0542811101000000123456
        const string codice = "0542811101000000123456";
        var iban = CbiParser.IbanDalCodice(codice);

        Assert.Equal("IT60X0542811101000000123456", iban);
        Assert.True(CbiParser.CodiceItaliano(codice));
        Assert.Null(CbiParser.ErroreIbanDelConto(iban!, codice));

        // Un codice di 22 caratteri che inizia con lettere è un IBAN estero (es. DE), non italiano
        const string codiceTedesco = "DE89370400440532013000";
        Assert.False(CbiParser.CodiceItaliano(codiceTedesco));
        Assert.Null(CbiParser.IbanDalCodice(codiceTedesco));
        Assert.Null(CbiParser.ErroreIbanDelConto(codiceTedesco, codiceTedesco));
    }

    [Fact]
    public void ErroreIbanDelConto_RifiutaIbanNonValidoODiAltroConto()
    {
        const string codice = "0542811101000000123456";

        Assert.NotNull(CbiParser.ErroreIbanDelConto("IT00X0542811101000000123456", codice));
        Assert.NotNull(CbiParser.ErroreIbanDelConto("IT60X0542811101000000123457", codice));
        Assert.NotNull(CbiParser.ErroreIbanDelConto("DE89370400440532013000", codice));
    }
}
