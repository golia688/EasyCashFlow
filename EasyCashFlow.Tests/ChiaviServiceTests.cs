using System.IO;
using System.Text.RegularExpressions;
using EasyCashFlow.Services;
using Xunit;

namespace EasyCashFlow.Tests;

[Collection("DatiSuDisco")]
public class ChiaviServiceTests : IDisposable
{
    private readonly ChiaviService _chiavi = new(new LogService());

    public ChiaviServiceTests()
    {
        DatiSuDiscoFixture.PulisciCartellaDati();
    }

    public void Dispose()
    {
        DatiSuDiscoFixture.PulisciCartellaDati(chiavi: _chiavi);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("123456789", false)]
    [InlineData("          ", false)]
    [InlineData("1234567890", true)]
    [InlineData("una frase sicura", true)]
    public void PasswordAccettabile_RispettaLunghezzaMinima(string? password, bool attesa)
    {
        Assert.Equal(attesa, ChiaviService.PasswordAccettabile(password));
    }

    [Fact]
    public void CreaSbloccaEBlocca_CicloCompleto()
    {
        const string password = "password-robusta-1";
        var codice = _chiavi.Crea(password);

        Assert.True(_chiavi.FileEsiste);
        Assert.True(_chiavi.Sbloccato);
        Assert.Matches(@"^[ABCDEFGHJKMNPQRSTUVWXYZ23456789]{5}(-[ABCDEFGHJKMNPQRSTUVWXYZ23456789]{5}){5}$", codice);

        var chiaveOriginale = _chiavi.ChiaveDati.ToArray();
        Assert.Equal(32, chiaveOriginale.Length);
        Assert.True(_chiavi.PasswordGiusta(password));
        Assert.False(_chiavi.PasswordGiusta("password-sbagliata"));

        _chiavi.Blocca();
        Assert.False(_chiavi.Sbloccato);
        Assert.Throws<InvalidOperationException>(() => _ = _chiavi.ChiaveDati);

        Assert.False(_chiavi.Sblocca("password-sbagliata"));
        Assert.True(_chiavi.Sblocca(password));
        Assert.Equal(chiaveOriginale, _chiavi.ChiaveDati);
    }

    [Fact]
    public void SbloccaConCodice_AccettaFormattazioneLiberaEInvalidaVecchioDopoRinnovo()
    {
        var codice = _chiavi.Crea("password-iniziale-1");
        var chiaveOriginale = _chiavi.ChiaveDati.ToArray();
        _chiavi.Blocca();

        var senzaTrattiniEMinuscolo = codice.Replace("-", " ").ToLowerInvariant();
        Assert.False(_chiavi.SbloccaConCodice("AAAAA-BBBBB-CCCCC-DDDDD-EEEEE-FFFFF"));
        Assert.True(_chiavi.SbloccaConCodice(senzaTrattiniEMinuscolo));
        Assert.Equal(chiaveOriginale, _chiavi.ChiaveDati);

        var nuovoCodice = _chiavi.NuovoCodiceRecupero();
        Assert.NotEqual(codice, nuovoCodice);
        _chiavi.Blocca();

        Assert.False(_chiavi.SbloccaConCodice(codice));
        Assert.True(_chiavi.SbloccaConCodice(nuovoCodice));
    }

    [Fact]
    public void CambiaPassword_MantieneChiaveDatiERifiutaVecchiaPassword()
    {
        _chiavi.Crea("vecchia-password-1");
        var chiaveOriginale = _chiavi.ChiaveDati.ToArray();

        _chiavi.CambiaPassword("nuova-password-sicura-2");
        _chiavi.Blocca();

        Assert.False(_chiavi.Sblocca("vecchia-password-1"));
        Assert.True(_chiavi.Sblocca("nuova-password-sicura-2"));
        Assert.Equal(chiaveOriginale, _chiavi.ChiaveDati);
    }

    [Fact]
    public void Sblocca_SeParametriArgon2Manomessi_FalliscePerAAD()
    {
        const string password = "password-anti-downgrade";
        _chiavi.Crea(password);
        _chiavi.Blocca();

        var json = File.ReadAllText(PercorsiDati.Chiave);
        var manomesso = Regex.Replace(json, @"""memoriaKiB""\s*:\s*65536", "\"memoriaKiB\": 1024");
        Assert.NotEqual(json, manomesso);
        File.WriteAllText(PercorsiDati.Chiave, manomesso);

        Assert.False(_chiavi.Sblocca(password));
        Assert.False(_chiavi.Sbloccato);
    }
}
