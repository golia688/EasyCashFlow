using System.IO;
using EasyCashFlow.Services;
using Xunit;

namespace EasyCashFlow.Tests;

[CollectionDefinition("DatiSuDisco", DisableParallelization = true)]
public sealed class DatiSuDiscoCollection : ICollectionFixture<DatiSuDiscoFixture>
{
}

public sealed class DatiSuDiscoFixture
{
    public DatiSuDiscoFixture()
    {
        SQLitePCL.Batteries_V2.Init();
    }

    public static void PulisciCartellaDati(DatabaseService? database = null, ChiaviService? chiavi = null)
    {
        chiavi?.Blocca();
        database?.Chiudi();
        if (Directory.Exists(PercorsiDati.Cartella))
            Directory.Delete(PercorsiDati.Cartella, recursive: true);
    }

    public static string PercorsoEsempio(string nomeFile) =>
        Path.Combine(AppContext.BaseDirectory, "esempi", nomeFile);
}
