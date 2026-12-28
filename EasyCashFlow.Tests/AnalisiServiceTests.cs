using EasyCashFlow.Models;
using EasyCashFlow.Services;
using Xunit;

namespace EasyCashFlow.Tests;

public class AnalisiServiceTests
{
    [Fact]
    public void Durata_CalcolaMesiIncompletiInProporzioneAiGiorni()
    {
        var periodo = new PeriodoAnalisi("Anno 2026", new(2026, 1, 1), new(2026, 12, 31));
        var (mesi, incompleti) = AnalisiService.Durata(periodo, new(2026, 9, 1), new(2026, 10, 20));

        // settembre completo (1) + ottobre 20/31 (0,64516...) = 1,65
        Assert.Equal(1.65m, mesi);
        var nota = Assert.Single(incompleti);
        Assert.Contains("20 giorni su 31", nota);
    }

    [Fact]
    public void PerMese_IncludeMesiVuotiIntermediAZero()
    {
        var movimenti = new List<MovimentoCbi>
        {
            new("C1", new(2026, 1, 10), new(2026, 1, 10), 100m, "4800", "R1", "E", "E"),
            new("C1", new(2026, 3, 5), new(2026, 3, 5), -40m, "4300", "R2", "U", "U")
        };

        var mesi = AnalisiService.PerMese(movimenti);

        Assert.Equal(3, mesi.Count);
        Assert.Equal(100m, mesi[0].Entrate);
        Assert.Equal(0m, mesi[1].Entrate);
        Assert.Equal(0m, mesi[1].Uscite);
        Assert.Equal(40m, mesi[2].Uscite);
    }

    [Theory]
    [InlineData(1, "1 mese")]
    [InlineData(3, "3 mesi")]
    [InlineData(2.65, "2,65 mesi")]
    public void TestoMesi_FormattaInItaliano(decimal mesi, string atteso)
    {
        Assert.Equal(atteso, AnalisiService.TestoMesi(mesi));
    }

    [Fact]
    public void Simula_ProiettaSaldiConEccezioniMensili()
    {
        var base_ = new BaseSimulazione(
            new PeriodoAnalisi("Test", new(2026, 1, 1), new(2026, 3, 31)),
            Mesi: 3,
            MesiIncompleti: [],
            EntrateMedie: 2000m,
            UsciteMedie: 1500m,
            InvestitoMedio: 200m,
            SaldoIniziale: new PuntoSaldo(new(2026, 3, 31), 5000m),
            Storico: [],
            Gruppi: [],
            StraordinariEsclusi: 0,
            TotaleStraordinariEsclusi: 0);

        var eccezioni = new Dictionary<DateOnly, decimal>
        {
            [new(2026, 5, 1)] = -100m
        };

        var simulati = AnalisiService.Simula(base_, mesi: 3, nettoUnico: 500m, investito: 200m, eccezioni);

        Assert.Equal(3, simulati.Count);
        // Aprile: 5000 + 500 - 200 = 5300
        Assert.Equal(5300m, simulati[0].Saldo);
        Assert.False(simulati[0].NettoModificato);
        // Maggio: 5300 + (-100) - 200 = 5000
        Assert.Equal(5000m, simulati[1].Saldo);
        Assert.True(simulati[1].NettoModificato);
        // Giugno: 5000 + 500 - 200 = 5300
        Assert.Equal(5300m, simulati[2].Saldo);
    }
}

[Collection("DatiSuDisco")]
public class AnalisiServiceDatabaseTests : IDisposable
{
    private readonly LogService _log = new();
    private readonly DatabaseService _db;
    private readonly ChiaviService _chiavi;
    private readonly AnalisiService _analisi;

    private const string ContoA = "0542811101000000000001";
    private const string ContoB = "0542811101000000000002";

    public AnalisiServiceDatabaseTests()
    {
        DatiSuDiscoFixture.PulisciCartellaDati();
        _chiavi = new ChiaviService(_log);
        _db = new DatabaseService(_log);
        _chiavi.Crea("password-di-test-lunga");
        _db.Inizializza(_chiavi.ChiaveDati);
        _analisi = new AnalisiService(_db, _log, new PreferenzeService(_db, _log));
    }

    public void Dispose()
    {
        DatiSuDiscoFixture.PulisciCartellaDati(_db, _chiavi);
    }

    [Fact]
    public void CalcolaEDettaglio_GestisceTipiStraordinariEVariazioneSaldo()
    {
        _db.RegistraConti([
            new ContoCorrente(ContoA, "IT00A", "05428", "EUR", "Conto A")
        ]);
        _db.SalvaRegolaCbi("27", "Stipendio", TipoGruppo.Ordinario, ricorrente: true);
        _db.SalvaRegolaCbi("43", "Spese carta", TipoGruppo.Ordinario, ricorrente: false);
        _db.SalvaRegolaCbi("83", "Investimenti", TipoGruppo.Investimento, ricorrente: true);
        _db.SalvaRegolaCbi("34", "Giroconti", TipoGruppo.Giroconto, ricorrente: false);

        var movimenti = new List<MovimentoCbi>
        {
            new(ContoA, new(2026, 10, 1), new(2026, 10, 1), 2000m, "2700", "R1", "Stipendio", "Stipendio"),
            new(ContoA, new(2026, 10, 10), new(2026, 10, 10), -500m, "4300", "R2", "Spesa", "Spesa ordinaria"),
            new(ContoA, new(2026, 10, 12), new(2026, 10, 12), -300m, "4300", "R3", "Condizionatore", "Spesa straordinaria", Straordinario: true),
            new(ContoA, new(2026, 10, 15), new(2026, 10, 15), -200m, "8300", "R4", "PAC", "PAC mensile"),
            new(ContoA, new(2026, 10, 20), new(2026, 10, 20), -100m, "3400", "R5", "Giroconto", "Verso risparmio")
        };
        _db.InserisciMovimenti(movimenti, "test.txt");
        _db.ImpostaStraordinario([movimenti[2].Chiave], true);

        _db.SalvaSaldi([
            new SaldoGiornaliero(ContoA, new(2026, 9, 30), 1000m, 1000m),
            new SaldoGiornaliero(ContoA, new(2026, 10, 31), 1000m, 1900m)
        ]);

        var periodo = new PeriodoAnalisi("Ottobre 2026", new(2026, 10, 1), new(2026, 10, 31));
        var senzaStraordinari = _analisi.Calcola(periodo, [ContoA], escludiStraordinari: true);

        Assert.Equal(2000m, senzaStraordinari.Indicatori.Entrate);
        Assert.Equal(500m, senzaStraordinari.Indicatori.Uscite);
        Assert.Equal(1500m, senzaStraordinari.Indicatori.Netto);
        Assert.Equal(0.75m, senzaStraordinari.Indicatori.TassoRisparmio);
        Assert.Equal(200m, senzaStraordinari.Indicatori.InvestitoNetto);
        Assert.Equal(-100m, senzaStraordinari.Indicatori.Giroconti);
        Assert.Equal(-300m, senzaStraordinari.Indicatori.StraordinariEsclusi);
        Assert.Equal(1, senzaStraordinari.Indicatori.NumeroStraordinariEsclusi);
        Assert.Equal(1000m, senzaStraordinari.Indicatori.SaldoIniziale);
        Assert.Equal(1900m, senzaStraordinari.Indicatori.SaldoFinale);
        Assert.Equal(900m, senzaStraordinari.Indicatori.VariazioneSaldo);

        var dettaglioUscite = _analisi.Dettaglio(Indicatore.Uscite, periodo, [ContoA], escludiStraordinari: true);
        Assert.Single(dettaglioUscite.Inclusi);
        Assert.Contains(dettaglioUscite.Esclusi, e => e.Movimento.Riferimento == "R3" && e.Motivo.Contains("Straordinario"));

        // Il saldo include sempre tutti i movimenti, anche con escludiStraordinari = true
        var dettaglioSaldo = _analisi.Dettaglio(Indicatore.Saldo, periodo, [ContoA], escludiStraordinari: true);
        Assert.Equal(5, dettaglioSaldo.Inclusi.Count);
        Assert.Empty(dettaglioSaldo.Esclusi);
    }

    [Fact]
    public void MeseUltimoMovimento_ConDueContiADateDiverse_SiFermaAlContoMenoAggiornato()
    {
        _db.RegistraConti([
            new ContoCorrente(ContoA, "IT00A", "05428", "EUR", "Conto A"),
            new ContoCorrente(ContoB, "IT00B", "05428", "EUR", "Conto B")
        ]);
        _db.SalvaSaldi([
            new SaldoGiornaliero(ContoA, new(2026, 10, 31), 1000m, 1000m),
            new SaldoGiornaliero(ContoB, new(2026, 11, 5), 2000m, 2000m)
        ]);

        Assert.True(_analisi.ContiAggiornatiADateDiverse());
        var mese = _analisi.MeseUltimoMovimento();
        Assert.NotNull(mese);
        Assert.Equal(new DateOnly(2026, 10, 1), mese.Dal);
        Assert.Equal(new DateOnly(2026, 10, 31), mese.Al);

        var meseSoloB = _analisi.MeseUltimoMovimento([ContoB]);
        Assert.Equal(new DateOnly(2026, 11, 1), meseSoloB!.Dal);
        Assert.Equal(new DateOnly(2026, 11, 5), meseSoloB.Al);
    }

    [Fact]
    public void Periodi_MesiCompletiFinisconoConUltimoMeseFinito()
    {
        _db.RegistraConti([new ContoCorrente(ContoA, "IT00A", "05428", "EUR", "Conto A")]);
        _db.InserisciMovimenti([
            new(ContoA, new(2026, 9, 1), new(2026, 9, 1), 100m, "2700", "R1", "A", "A"),
            new(ContoA, new(2026, 11, 3), new(2026, 11, 3), 100m, "2700", "R2", "B", "B")
        ], "test.txt");

        var periodi = _analisi.Periodi();
        var ultimoCompleto = periodi.First(p => p.Nome == "Ultimo mese completo");

        Assert.Equal(new DateOnly(2026, 10, 1), ultimoCompleto.Dal);
        Assert.Equal(new DateOnly(2026, 10, 31), ultimoCompleto.Al);
    }
}
