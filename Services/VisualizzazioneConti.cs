namespace EasyCashFlow.Services;

/// <summary>Regole comuni per mostrare la colonna del conto nelle griglie di movimenti quando sono
/// selezionati più conti e per ricavare il nome leggibile di un conto dal suo codice.</summary>
public static class VisualizzazioneConti
{
    /// <summary>Vero se la selezione riguarda più di un conto. In tutto il programma una selezione vuota
    /// significa "tutti i conti".</summary>
    public static bool PiuDiUnConto(IReadOnlyCollection<string> contiSelezionati, int totaleConti) =>
        contiSelezionati.Count > 1 || (contiSelezionati.Count == 0 && totaleConti > 1);

    public static string Nome(IReadOnlyDictionary<string, string> nomiConti, string codice) =>
        nomiConti.GetValueOrDefault(codice, codice);
}
