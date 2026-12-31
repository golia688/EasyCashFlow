using EasyCashFlow.Services;
using Xunit;

namespace EasyCashFlow.Tests;

public class VisualizzazioneContiTests
{
    [Theory]
    [InlineData(new string[0], 0, false)]
    [InlineData(new string[0], 1, false)]
    [InlineData(new string[0], 2, true)]
    [InlineData(new[] { "C1" }, 1, false)]
    [InlineData(new[] { "C1" }, 2, false)]
    [InlineData(new[] { "C1", "C2" }, 2, true)]
    [InlineData(new[] { "C1", "C2", "C3" }, 3, true)]
    public void PiuDiUnConto_RispettaConvenzioneFiltroVuotoETotale(string[] selezionati, int totaleConti, bool atteso)
    {
        Assert.Equal(atteso, VisualizzazioneConti.PiuDiUnConto(selezionati, totaleConti));
    }

    [Fact]
    public void Nome_RestituisceNomeONelRipiegoCodice()
    {
        var nomi = new Dictionary<string, string> { ["C1"] = "Conto di casa" };

        Assert.Equal("Conto di casa", VisualizzazioneConti.Nome(nomi, "C1"));
        Assert.Equal("C2", VisualizzazioneConti.Nome(nomi, "C2"));
    }
}
