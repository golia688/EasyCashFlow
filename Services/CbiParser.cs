using System.Globalization;
using System.Text.RegularExpressions;
using EasyCashFlow.Models;

namespace EasyCashFlow.Services;

/// <summary>
/// Legge un flusso CBI "Rendicontazione saldi e movimenti di conti correnti" (CBI-RND-001, capitolo 2;
/// il tracciato è descritto in docs/05-formato-cbi.md). Ogni rendicontazione è una giornata di un conto:
/// 61 saldo iniziale, 62 movimento seguito da 0-5 record 63 di informazioni, 64 saldo finale, 65 liquidità
/// future (ignorato); il flusso è racchiuso tra RH (testa) ed EF (coda).
/// </summary>
/// <summary>Il file non è un flusso CBI "saldi e movimenti" che il programma sa leggere: il messaggio è per
/// l'utente. La lettura si ferma e non si salva niente.</summary>
public class FileNonCbiException(string messaggio) : Exception(messaggio);

public class CbiParser
{
    private static readonly CultureInfo Italiano = CultureInfo.GetCultureInfo("it-IT");

    // i soli record della funzione "saldi e movimenti" (CBI-RND-001, capitolo 2)
    private static readonly HashSet<string> RecordPrevisti = ["RH", "61", "62", "63", "64", "65", "EF"];

    internal const string NonCbi = "Il file non è un export CBI \"saldi e movimenti\": in home banking scegli il formato CBI, di testo o XML, oppure Excel; il PDF non va bene.";
    private readonly LogService _log;

    public CbiParser(LogService log)
    {
        _log = log;
    }

    // Una giornata chiusa dal record 64. I controlli sui saldi si fanno alla fine, conto per conto e in
    // ordine di data, perché le banche non scrivono tutte le giornate nello stesso ordine: c'è chi va
    // dalla più vecchia alla più recente e chi al contrario (export di un tester, 05/11/2026).
    // Serve anche al lettore XML (CbiXmlParser), che fa gli stessi controlli sui saldi.
    // Somma: dei movimenti della giornata; PrimaValuta: la data valuta più vecchia tra i suoi movimenti.
    internal record Giornata(string Conto, DateOnly Data, decimal Iniziale, decimal Finale, int Movimenti, decimal Somma,
        DateOnly? PrimaValuta)
    {
        public bool Quadra => Iniziale + Somma == Finale;

        public static Giornata Di(string conto, DateOnly data, decimal iniziale, decimal finale, List<MovimentoCbi> movimenti) =>
            new(conto, data, iniziale, finale, movimenti.Count, movimenti.Sum(m => m.Importo),
                movimenti.Count > 0 ? movimenti.Min(m => m.DataValuta) : null);
    }

    public RisultatoImportCbi Leggi(IEnumerable<string> righe)
    {
        var conti = new Dictionary<string, ContoCorrente>();
        var movimenti = new List<MovimentoCbi>();
        var giornate = new List<Giornata>();
        var scartati = new List<RecordScartato>();
        var avvisi = new List<string>();

        // stato della giornata (rendicontazione) in lettura
        var giorno = new List<MovimentoCbi>();
        string? numeroUltimo = null;        // numero del 62 a cui si attaccano i 63 che lo seguono
        bool ultimaParteStrutturata = false;
        DateOnly dataGiorno = default;
        decimal saldoIniziale = 0m;
        string conto = "";
        string divisa = "";

        // controlli del record di coda EF: rendicontazioni (record 61) e record dalla testa alla coda
        bool trovatoEf = false;
        int rendicontazioni = 0, recordFlusso = 0;
        int ritrasmissioni = 0, riferimentiLunghi = 0;
        int numeroRiga = 0;
        bool giaLetto = false;      // letto almeno un record: il primo deve essere la testa RH

        // L'avviso per l'utente (riepilogo dell'importazione) è completo; nel log conto e importi sono mascherati.
        void Avvisa(string testo, string codiceConto, decimal? importo = null)
        {
            var completo = testo.Replace("{conto}", codiceConto);
            var mascherato = testo.Replace("{conto}", Mascherato.Conto(codiceConto));
            if (importo is { } i)
            {
                completo = completo.Replace("{importo}", i.ToString("N2", Italiano));
                mascherato = mascherato.Replace("{importo}", Mascherato.Importo(i));
            }
            avvisi.Add(completo);
            _log.Avviso(mascherato);
        }

        // Se una giornata si interrompe senza il record 64 (file troncato), tiene comunque
        // i movimenti letti e segnala il problema.
        void ChiudiGiornataIncompleta()
        {
            numeroUltimo = null;
            if (giorno.Count == 0) return;
            movimenti.AddRange(giorno);
            Avvisa($"Conto {{conto}}, {dataGiorno:dd/MM/yyyy}: giornata incompleta nel file (manca il saldo finale).", conto);
            giorno.Clear();
        }

        _log.Trace("Lettura del file CBI avviata");

        foreach (var riga in righe)
        {
            numeroRiga++;

            if (riga.Length < 3)
            {
                if (_log.DebugAttivo)
                    _log.Debug($"Riga {numeroRiga}: troppo corta ({riga.Length} caratteri), ignorata");
                continue;
            }

            var tipo = riga.Substring(1, 2);
            recordFlusso++;
            if (_log.DebugAttivo)
                _log.Debug($"Riga {numeroRiga}: tipo {tipo}, lunghezza {riga.Length}");
            ControllaForma(riga, tipo, numeroRiga, primoRecord: !giaLetto, dopoLaCoda: trovatoEf);
            giaLetto = true;

            try
            {
                switch (tipo)
                {
                    case "RH":
                        // un nuovo flusso: i conteggi dell'EF valgono da qui
                        trovatoEf = false;
                        rendicontazioni = 0;
                        recordFlusso = 1;
                        _log.Trace($"Riga {numeroRiga}: record di testa RH, banca mittente {Campo(riga, 4, 8)}, creato il {Campo(riga, 14, 19)}");
                        break;

                    case "61": // saldo iniziale: apre la rendicontazione di un conto per una giornata
                        ChiudiGiornataIncompleta();
                        rendicontazioni++;
                        conto = Campo(riga, 53, 74);   // ABI + CAB + numero di conto
                        divisa = Campo(riga, 75, 77).Trim();
                        dataGiorno = Data(Campo(riga, 78, 83));
                        saldoIniziale = Importo(Campo(riga, 84, 84), Campo(riga, 85, 99));
                        if (Campo(riga, 29, 33) == "93011") ritrasmissioni++;
                        _log.Trace($"Riga {numeroRiga}: conto {Mascherato.Conto(conto)}, giornata {dataGiorno:dd/MM/yyyy}, " +
                                   $"causale {Campo(riga, 29, 33)}, saldo iniziale {Mascherato.Importo(saldoIniziale)}");

                        if (!conti.ContainsKey(conto))
                        {
                            conti[conto] = LeggiConto(riga, conto);
                            _log.Trace($"Riga {numeroRiga}: conto {Mascherato.Conto(conto)} trovato nel file, IBAN " +
                                       (conti[conto].Iban == "" ? "non ricavabile" : Mascherato.Iban(conti[conto].Iban)));
                        }
                        break;

                    case "62": // movimento: se non è interpretabile, viene scartato solo lui
                        numeroUltimo = null;
                        try
                        {
                            var numero = Campo(riga, 11, 13);
                            var causale = Campo(riga, 42, 45);     // causale CBI (42-43) + causale interna della banca (44-45)

                            // Il riferimento della banca occupa 62-77 (16 caratteri). Fino al 05/11/2026 si
                            // leggeva 62-76: il riferimento fa parte della chiave primaria, e leggerlo più lungo
                            // farebbe rientrare come nuovi i movimenti già importati. Si continua con 15 caratteri
                            // e si segnala nel log se la posizione 77 è usata (docs/05-formato-cbi.md, sezione 8).
                            if (Campo(riga, 77, 77).Trim() != "") riferimentiLunghi++;

                            var movimento = new MovimentoCbi(
                                Conto: conto,
                                DataContabile: Data(Campo(riga, 20, 25)),
                                DataValuta: Data(Campo(riga, 14, 19)),
                                Importo: Importo(Campo(riga, 26, 26), Campo(riga, 27, 41)),
                                Causale: causale,
                                Riferimento: Campo(riga, 62, 76).Trim(),
                                DescrizioneBreve: Campo(riga, 87, 120).Trim(),
                                DescrizioneEstesa: "",
                                RigaFile: numeroRiga);

                            // per gli assegni (causale CBI 13) il numero dell'assegno sta in 46-61
                            var assegno = Campo(riga, 46, 61).Trim();
                            ultimaParteStrutturata = false;
                            if (CausaliCbi.Di(causale) == "13" && assegno != "")
                            {
                                movimento = movimento with { DescrizioneEstesa = $"Assegno n. {assegno}" };
                                ultimaParteStrutturata = true;
                            }

                            giorno.Add(movimento);
                            numeroUltimo = numero;
                            _log.Trace($"Riga {numeroRiga}: movimento {numero} del {movimento.DataContabile:dd/MM/yyyy}, " +
                                       $"valuta {movimento.DataValuta:dd/MM/yyyy}, importo {Mascherato.Importo(movimento.Importo)}, causale {movimento.Causale}, " +
                                       $"rif. {Mascherato.Testo(movimento.Riferimento)}, descrizione {Mascherato.Testo(movimento.DescrizioneBreve)}");
                        }
                        catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException)
                        {
                            var scarto = new RecordScartato(MotivoScarto.RigaNonValida,
                                $"Movimento non interpretabile: {ex.Message}", numeroRiga, riga);
                            scartati.Add(scarto);
                            _log.Scarto(scarto);
                            _log.EccezioneGestita($"lettura del movimento a riga {numeroRiga}", ex);
                        }
                        break;

                    case "63": // informazioni del movimento che lo precede (fino a 5 record)
                        if (numeroUltimo is not null && Campo(riga, 11, 13) == numeroUltimo)
                        {
                            var (testo, strutturata, prosegue) = Informazioni(riga);
                            var precedente = giorno[^1].DescrizioneEstesa;
                            var separatore = precedente == "" || prosegue ? ""
                                : strutturata || ultimaParteStrutturata ? " · " : " ";
                            if (testo != "")
                                giorno[^1] = giorno[^1] with { DescrizioneEstesa = precedente + separatore + testo };
                            ultimaParteStrutturata = strutturata;
                            _log.Trace($"Riga {numeroRiga}: informazioni del movimento {numeroUltimo}" +
                                       (strutturata ? $" (struttura {Campo(riga, 14, 16)})" : ""));
                        }
                        else
                        {
                            var scarto = new RecordScartato(MotivoScarto.RigaNonValida,
                                $"Descrizione estesa senza movimento corrispondente (numero {Campo(riga, 11, 13)})",
                                numeroRiga, riga);
                            scartati.Add(scarto);
                            _log.Scarto(scarto);
                        }
                        break;

                    case "64": // saldo finale: chiude la giornata
                        numeroUltimo = null;
                        var saldoFinale = Importo(Campo(riga, 20, 20), Campo(riga, 21, 35));
                        var quadra = saldoIniziale + giorno.Sum(m => m.Importo) == saldoFinale;

                        var divisa64 = Campo(riga, 11, 13).Trim();
                        if (divisa64 != divisa)
                            Avvisa($"Conto {{conto}}, {dataGiorno:dd/MM/yyyy}: la divisa del saldo finale ({divisa64}) è diversa da quella del saldo iniziale ({divisa}).", conto);
                        if (TryData(Campo(riga, 14, 19)) is { } data64 && data64 != dataGiorno)
                            Avvisa($"Conto {{conto}}, {dataGiorno:dd/MM/yyyy}: la data del saldo finale è diversa da quella del saldo iniziale.", conto);

                        _log.Trace($"Riga {numeroRiga}: fine giornata {dataGiorno:dd/MM/yyyy}, {giorno.Count} movimenti, " +
                                   $"saldo finale {Mascherato.Importo(saldoFinale)}, quadratura {(quadra ? "OK" : "NON OK")}");
                        if (_log.TraceAttivo)
                            _log.Trace("   " + CalcoloQuadratura(saldoIniziale, giorno, saldoFinale));
                        movimenti.AddRange(giorno);
                        giornate.Add(Giornata.Di(conto, dataGiorno, saldoIniziale, saldoFinale, giorno));
                        giorno.Clear();
                        break;

                    case "EF":
                        trovatoEf = true;
                        ControllaCoda(riga, rendicontazioni, recordFlusso, avvisi);
                        _log.Trace($"Riga {numeroRiga}: record di coda EF");
                        break;

                    // il record 65 (liquidità future) non serve
                }
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException)
            {
                // errore su un record strutturale (61, 64): l'integrità del file è compromessa. Il messaggio di
                // .NET (che può contenere un pezzo della riga) va solo nel log, mascherato.
                _log.EccezioneGestita($"lettura del record {tipo} a riga {numeroRiga}", ex);
                throw new FileNonCbiException($"La riga {numeroRiga} (record {tipo}) non ha il formato previsto dal " +
                    "tracciato CBI: il file potrebbe essere rovinato o modificato. Scaricalo di nuovo dalla banca.");
            }
        }

        if (!giaLetto)
            throw new FileNonCbiException("Il file è vuoto: non contiene nessun record CBI. " + NonCbi);

        ChiudiGiornataIncompleta();
        var fuoriPeriodo = new List<GiornataFuoriPeriodo>();
        ControllaSaldi(giornate, Avvisa, fuoriPeriodo, _log.TraceAttivo ? _log.Trace : null);

        if (!trovatoEf)
            avvisi.Add("Il file non termina con il record di coda EF: potrebbe essere incompleto.");
        if (ritrasmissioni > 0)
            avvisi.Add("Il file è una ritrasmissione della banca (causale 93011): i movimenti già importati risultano già presenti.");

        if (riferimentiLunghi > 0)
            _log.Avviso($"{riferimentiLunghi} movimenti con la posizione 77 del riferimento usata: il riferimento è letto di 15 caratteri (62-76)");

        _log.Trace($"Lettura completata: {conti.Count} conti, {movimenti.Count} movimenti, {giornate.Count} giornate, " +
                   $"{scartati.Count} righe scartate, {avvisi.Count} avvisi");

        var saldi = giornate.Select(g => new SaldoGiornaliero(g.Conto, g.Data, g.Iniziale, g.Finale)).ToList();
        return new RisultatoImportCbi(conti.Values.ToList(), movimenti, saldi, scartati, avvisi, fuoriPeriodo);
    }

    // Controlli formali su ogni riga, prima di interpretarla (dal 05/11/2026: prima un file qualunque veniva
    // letto lo stesso, e da un testo con righe simili a record CBI si importavano movimenti, docs/05 sezione 11).
    // Alla prima riga sbagliata la lettura si ferma: niente arriva al database.
    private static void ControllaForma(string riga, string tipo, int numeroRiga, bool primoRecord, bool dopoLaCoda)
    {
        // un file binario (PDF, Excel, zip, immagini) ha caratteri di controllo: un file CBI è solo testo
        if (riga.Any(c => c < ' ' && c != '	'))
            throw new FileNonCbiException($"Il file non è di testo (riga {numeroRiga}). " + NonCbi);

        if (primoRecord && tipo != "RH")
        {
            // EC è l'estratto conto periodico (CBI-RND-001, capitolo 3), le altre teste di due lettere sono
            // altri flussi CBI (bonifici, Ri.Ba., ...)
            if (tipo == "EC")
                throw new FileNonCbiException("Il file è un estratto conto periodico CBI (record di testa EC): il programma " +
                    "legge solo la rendicontazione giornaliera \"saldi e movimenti\" (testa RH). In home banking scegli quella.");
            throw new FileNonCbiException(riga[0] == ' ' && tipo.All(char.IsAsciiLetterUpper)
                ? $"Il file è un flusso CBI di un altro tipo (record di testa {tipo}), non la rendicontazione dei movimenti del conto. " + NonCbi
                : "Il file non inizia con il record di testa RH. " + NonCbi);
        }

        if (riga[0] != ' ' || !RecordPrevisti.Contains(tipo))
            throw new FileNonCbiException($"La riga {numeroRiga} non è un record CBI \"saldi e movimenti\". " + NonCbi);

        if (riga.Length > 120)
            throw new FileNonCbiException($"La riga {numeroRiga} è lunga {riga.Length} caratteri: nel formato CBI le righe " +
                "sono di 120 caratteri. " + NonCbi);

        if (dopoLaCoda && tipo != "RH")
            throw new FileNonCbiException($"La riga {numeroRiga} viene dopo il record di coda EF, ma non apre un nuovo flusso: " +
                "il file è stato modificato o unito ad altro.");
    }

    // Controlli sui saldi, per conto e in ordine di data.
    // - Quadratura: saldo iniziale + movimenti = saldo finale. Per CBI-RND-001 è obbligatoria: il saldo
    //   iniziale è "di quadratura", ottenuto togliendo dal finale i movimenti della giornata.
    // - Continuità: il saldo iniziale coincide con il finale del giorno precedente. La specifica non la
    //   garantisce (proprio perché il saldo iniziale è di quadratura), ma se manca di solito mancano dei
    //   movimenti, quindi lo si dice.
    // - Operazioni non contabilizzate (export fatto in giornata): giornata senza movimenti, finale uguale
    //   a quello del giorno prima, solo l'iniziale diverso. È un solo fatto, con un solo avviso chiaro.
    // - Movimenti fuori periodo (dal 09/12): certe banche scelgono i movimenti dell'export per data valuta, ma
    //   li mettono nelle giornate per data contabile. Un movimento contabilizzato nei primi giorni del file
    //   con valuta precedente al primo giorno (pagamenti con carta, bolli) resta fuori, e la sua giornata non
    //   quadra (export di un utente del 06/12/2026: valute del 30/09 contabilizzate il 05/10 e il 07/10).
    //   Se tutti i movimenti di una giornata restano fuori, manca la giornata intera e il saldo non continua
    //   da quella prima a quella dopo (stesso giorno, altro conto: spariti il 02/10 e il 07/10).
    //   Lo si riconosce così: è nei primi giorni del file e nessun movimento del conto nel file ha la valuta
    //   prima del primo giorno. Non diventa un avviso qui: lo decide l'importazione, guardando se nel
    //   database, con i movimenti di export precedenti, i saldi tornano.
    internal const int GiorniFuoriPeriodo = 15;

    /// <summary>Il calcolo della quadratura di una giornata, per il log: iniziale + ogni movimento = atteso,
    /// confrontato con il finale.</summary>
    internal static string CalcoloQuadratura(decimal iniziale, IReadOnlyCollection<MovimentoCbi> movimenti, decimal finale)
    {
        var atteso = iniziale + movimenti.Sum(m => m.Importo);
        var termini = string.Concat(movimenti.Select(m => $" {Mascherato.Importo(m.Importo)} (valuta {m.DataValuta:dd/MM})"));
        return $"quadratura: iniziale {Mascherato.Importo(iniziale)}{termini} = {Mascherato.Importo(atteso)}; " +
               $"finale {Mascherato.Importo(finale)}; differenza (finale - calcolato) {Mascherato.Importo(finale - atteso)}";
    }

    // Il ragionamento sui movimenti fuori periodo di un conto, passo per passo, per il log Trace: da quali dati
    // parte, cosa ne ricava e cosa vale per le giornate che seguono.
    private static void TracciaFuoriPeriodo(Action<string> traccia, string conto, List<Giornata> delConto, DateOnly inizio,
        bool filtratoPerValuta)
    {
        var fine = inizio.AddDays(GiorniFuoriPeriodo);
        var movimenti = delConto.Sum(g => g.Movimenti);
        traccia($"Controllo dei saldi del conto {Mascherato.Conto(conto)}: {delConto.Count} giornate, dal {inizio:dd/MM/yyyy} " +
                $"al {delConto.Max(g => g.Data):dd/MM/yyyy} (date contabili), {movimenti} movimenti.");
        traccia("   Movimenti fuori periodo: alcune banche scelgono i movimenti dell'export per DATA VALUTA (dal primo giorno " +
                "in poi) ma li mettono nelle giornate per DATA CONTABILE. Allora un movimento contabilizzato nei primi giorni " +
                "con la valuta precedente al primo giorno (pagamenti con carta, bolli, interessi) resta fuori dal file, " +
                "e i saldi della sua giornata non tornano. Il programma cerca se è il caso di questo file:");
        traccia($"   1. Primo giorno del file (la data contabile più vecchia): {inizio:dd/MM/yyyy}.");

        // la giornata con la valuta più vecchia
        var piuVecchia = delConto.Where(g => g.PrimaValuta is not null).MinBy(g => g.PrimaValuta);
        if (piuVecchia is null)
        {
            traccia("   2. Nel file non ci sono movimenti di questo conto: non c'è niente da cercare, nessuna giornata è fuori periodo.");
            return;
        }
        traccia($"   2. Data valuta più vecchia tra i {movimenti} movimenti: {piuVecchia.PrimaValuta:dd/MM/yyyy}, " +
                $"in un movimento contabilizzato il {piuVecchia.Data:dd/MM/yyyy}.");

        if (!filtratoPerValuta)
        {
            traccia($"   3. Il {piuVecchia.PrimaValuta:dd/MM/yyyy} è PRIMA del primo giorno ({inizio:dd/MM/yyyy}): la banca ha messo nel " +
                    "file anche movimenti con la valuta precedente, quindi non li ha scelti per data valuta.");
            traccia("   4. Conclusione: nessuna giornata è fuori periodo. Una giornata che non quadra o un saldo che non continua " +
                    "danno l'avviso normale.");
            return;
        }
        traccia($"   3. Il {piuVecchia.PrimaValuta:dd/MM/yyyy} NON è prima del primo giorno ({inizio:dd/MM/yyyy}): nessun movimento " +
                "del file ha la valuta precedente all'inizio. In un export completo di solito qualcuno c'è, perché tra i movimenti " +
                "contabilizzati nei primi giorni molti hanno la valuta di qualche giorno prima. Se non ce n'è nessuno, " +
                $"probabilmente la banca ha scelto i movimenti per data valuta, dal {inizio:dd/MM/yyyy}, e quelli contabilizzati " +
                "dopo con la valuta precedente sono rimasti fuori. Da solo non lo dimostra (può anche darsi che non ce ne " +
                "fossero): lo dicono i saldi, giornata per giornata.");
        traccia($"   4. Conclusione: fino al {fine:dd/MM/yyyy} (i primi {GiorniFuoriPeriodo} giorni, oltre i quali la valuta di " +
                "un movimento non arriva così indietro) una giornata che non quadra, o un saldo che non continua da una " +
                "giornata all'altra, si considera fuori periodo: l'avviso lo decide l'importazione, guardando se nel database, " +
                $"con i movimenti di export precedenti, i saldi tornano. Dopo il {fine:dd/MM/yyyy} vale l'avviso normale.");
        traccia("   Le giornate, una per una:");
    }

    // traccia: il log Trace, per scrivere ogni passo dei controlli (null se il log non è in Trace)
    internal static void ControllaSaldi(List<Giornata> giornate, Action<string, string, decimal?> avvisa,
        List<GiornataFuoriPeriodo> fuoriPeriodo, Action<string>? traccia = null)
    {
        foreach (var delConto in giornate.GroupBy(g => g.Conto))
        {
            var inizio = delConto.Min(g => g.Data);
            var valute = delConto.Where(g => g.PrimaValuta is not null).Select(g => g.PrimaValuta!.Value).ToList();
            var filtratoPerValuta = valute.Count > 0 && valute.Min() >= inizio;
            bool FuoriPeriodo(DateOnly data) => filtratoPerValuta && data.DayNumber - inizio.DayNumber <= GiorniFuoriPeriodo;

            if (traccia is not null)
                TracciaFuoriPeriodo(traccia, delConto.Key, delConto.ToList(), inizio, filtratoPerValuta);

            Giornata? precedente = null;
            foreach (var g in delConto.OrderBy(g => g.Data))
            {
                var salto = precedente is not null && precedente.Finale != g.Iniziale;
                traccia?.Invoke($"   {g.Data:dd/MM/yyyy}: iniziale {Mascherato.Importo(g.Iniziale)} + movimenti {Mascherato.Importo(g.Somma)} " +
                                $"({g.Movimenti}) = {Mascherato.Importo(g.Iniziale + g.Somma)}, finale {Mascherato.Importo(g.Finale)}: " +
                                (g.Quadra ? "quadra" : $"NON quadra (mancano {Mascherato.Importo(g.Finale - g.Iniziale - g.Somma)})") +
                                (precedente is null ? "; prima giornata del conto"
                                    : salto ? $"; il finale del {precedente.Data:dd/MM/yyyy} era {Mascherato.Importo(precedente.Finale)}: " +
                                              $"SALTO di {Mascherato.Importo(g.Iniziale - precedente.Finale)}"
                                            : $"; continua dal finale del {precedente.Data:dd/MM/yyyy}") +
                                (g.PrimaValuta is { } pv ? $"; valuta più vecchia {pv:dd/MM/yyyy}" : "") +
                                $"; giorni dall'inizio {g.Data.DayNumber - inizio.DayNumber}");
                if (FuoriPeriodo(g.Data) && (salto || !g.Quadra) &&
                    !(g.Movimenti == 0 && precedente?.Finale == g.Finale))
                {
                    // le giornate sparite tra la precedente e questa, poi questa se non quadra
                    if (salto)
                        fuoriPeriodo.Add(new GiornataFuoriPeriodo(g.Conto, precedente!.Data.AddDays(1), g.Data.AddDays(-1),
                            inizio, precedente.Finale, g.Iniziale, g.Iniziale - precedente.Finale, Salto: true));
                    if (!g.Quadra)
                        fuoriPeriodo.Add(new GiornataFuoriPeriodo(g.Conto, g.Data, g.Data, inizio, g.Iniziale, g.Finale,
                            g.Finale - g.Iniziale - g.Somma, Salto: false));
                    traccia?.Invoke($"      -> {(salto && !g.Quadra ? "il saldo non continua e la giornata non quadra" : salto ? "il saldo non continua" : "la giornata non quadra")}, " +
                                    $"è al giorno {g.Data.DayNumber - inizio.DayNumber} dall'inizio (entro {GiorniFuoriPeriodo}) e il file " +
                                    "non ha valute prima dell'inizio: FUORI PERIODO. Mancano movimenti con valuta precedente" +
                                    (salto ? ", e le giornate tra le due sono sparite perché li avevano tutti così" : "") +
                                    ". L'avviso lo decide l'importazione, guardando il database.");
                    precedente = g;
                    continue;
                }

                if (precedente is not null && g.Movimenti == 0 && precedente.Finale == g.Finale && g.Iniziale != g.Finale)
                {
                    traccia?.Invoke("      -> nessun movimento e finale uguale a quello del giorno prima: operazioni non ancora contabilizzate");
                    var differenza = g.Iniziale - g.Finale;
                    avvisa($"Conto {{conto}}, {g.Data:dd/MM/yyyy}: la banca ha " +
                           $"{(differenza < 0 ? "tolto dal" : "aggiunto al")} saldo iniziale " +
                           "{importo} € di operazioni non ancora contabilizzate, che non sono nel file. " +
                           "Verranno importate con un export successivo.", g.Conto, Math.Abs(differenza));
                }
                else
                {
                    if (salto || !g.Quadra)
                        traccia?.Invoke("      -> non è fuori periodo perché " +
                                        (!filtratoPerValuta ? "il file ha movimenti con la valuta prima dell'inizio"
                                            : $"è al giorno {g.Data.DayNumber - inizio.DayNumber} dall'inizio, oltre i {GiorniFuoriPeriodo}") +
                                        ": avviso normale");
                    if (precedente is not null && precedente.Finale != g.Iniziale)
                        avvisa($"Conto {{conto}}, {g.Data:dd/MM/yyyy}: il saldo iniziale non coincide con il saldo finale " +
                               $"della giornata precedente nel file ({precedente.Data:dd/MM/yyyy}): potrebbero mancare dei movimenti.",
                               g.Conto, null);
                    if (!g.Quadra)
                        avvisa($"Conto {{conto}}, {g.Data:dd/MM/yyyy}: i movimenti non quadrano con i saldi.", g.Conto, null);
                }
                precedente = g;
            }
        }
    }

    // Il record di coda dichiara quante rendicontazioni (46-52) e quanti record (83-89, testa e coda
    // comprese) contiene il flusso: se non tornano, il file è stato tagliato o modificato.
    private void ControllaCoda(string riga, int rendicontazioni, int record, List<string> avvisi)
    {
        if (int.TryParse(Campo(riga, 46, 52), out var dichiarate) && dichiarate > 0 && dichiarate != rendicontazioni)
            avvisi.Add($"Il record di coda dichiara {dichiarate} rendicontazioni (giornate di un conto), " +
                       $"il file ne contiene {rendicontazioni}: potrebbe essere incompleto.");
        if (int.TryParse(Campo(riga, 83, 89), out var dichiarati) && dichiarati > 0 && dichiarati != record)
            avvisi.Add($"Il record di coda dichiara {dichiarati} righe, il file ne contiene {record}: potrebbe essere incompleto.");
        _log.Trace($"Record di coda: {Campo(riga, 46, 52).Trim()} rendicontazioni dichiarate ({rendicontazioni} lette), " +
                   $"{Campo(riga, 83, 89).Trim()} record dichiarati ({record} letti)");
    }

    // Un record 63. Dopo certe causali i primi 63 hanno una struttura fissa, riconoscibile dal "flag
    // struttura" in 14-16 (CBI-RND-001, par. 2.6); gli altri sono testo libero dalla posizione 14.
    // Restituisce il testo da aggiungere alla descrizione estesa, se è strutturato e se prosegue il testo
    // del 63 precedente senza separatore (RI2 continua RI1).
    private static (string Testo, bool Strutturata, bool Prosegue) Informazioni(string riga)
    {
        string C(int da, int a) => Pulisci(Campo(riga, da, a));

        static string Parti(params string?[] parti) =>
            string.Join(", ", parti.Where(p => !string.IsNullOrWhiteSpace(p)));

        return Campo(riga, 14, 16) switch
        {
            // giroconto o cash pooling: il conto dell'altra parte
            "KKK" => (Parti(C(17, 39) is { Length: > 0 } c ? $"Conto controparte {c}" : null), true, false),

            // bonifico ricevuto (causale CBI 48): ordinante, località, data dell'ordine, codice fiscale
            "YYY" => (Parti(
                C(41, 80) is { Length: > 0 } ordinante ? $"Ordinante: {ordinante}" : null,
                C(81, 120),
                TryDataEstesa(C(17, 24)) is { } data ? $"ordine del {data:dd/MM/yyyy}" : null,
                C(25, 40) is { Length: > 0 } fiscale ? $"cod. fiscale {fiscale}" : null), true, false),
            "YY2" => (Parti(
                C(17, 66) is { Length: > 0 } via ? $"Indirizzo ordinante: {via}" : null,
                C(67, 100) is { Length: > 0 } iban ? $"IBAN ordinante {iban}" : null), true, false),

            // bonifici da e per l'estero
            "ZZ1" => (Parti(
                ImportoConDivisa("importo originario", C(17, 34), C(35, 37)),
                ImportoConDivisa("regolato", C(38, 55), C(56, 58)),
                ImportoConDivisa("negoziato", C(59, 76), C(77, 79)),
                long.TryParse(C(80, 91), out var cambio) && cambio > 0
                    ? $"cambio {(cambio / 100000m).ToString("0.#####", Italiano)}" : null,
                ImportoConDivisa("commissioni", C(92, 104), ""),
                ImportoConDivisa("spese", C(105, 117), ""),
                C(118, 120) is { Length: > 0 } paese ? $"paese {paese}" : null), true, false),
            "ZZ2" => (Parti(C(17, 120) is { Length: > 0 } o ? $"Ordinante: {o}" : null), true, false),
            "ZZ3" => (Parti(
                C(17, 66) is { Length: > 0 } b ? $"Beneficiario: {b}" : null,
                C(67, 120) is { Length: > 0 } m ? $"motivazione: {m}" : null), true, false),

            // riconciliazione dei pagamenti XML
            "ID1" => (Parti(
                C(17, 51) is { Length: > 0 } msg ? $"Id messaggio {msg}" : null,
                C(52, 86) is { Length: > 0 } e2e ? $"Id end-to-end {e2e}" : null), true, false),
            "RI1" => (C(17, 120) is { Length: > 0 } ri ? $"Riconciliazione: {ri}" : "", true, false),
            "RI2" => (C(17, 52), true, true),

            _ => (C(14, 120), false, false)
        };
    }

    // un importo dei 63 strutturati, scritto all'italiana se si legge, altrimenti com'è nel file
    private static string? ImportoConDivisa(string nome, string valore, string divisa)
    {
        if (valore == "" || valore.Trim('0', ',', '.') == "") return null;
        var testo = decimal.TryParse(valore, NumberStyles.AllowDecimalPoint, Italiano, out var importo)
            ? importo.ToString("N2", Italiano)
            : valore;
        return $"{nome} {testo}{(divisa != "" ? " " + divisa : "")}";
    }

    // Dati del conto dal record 61. L'IBAN si compone con paese e cifre di controllo (100-103),
    // CIN (52) e ABI + CAB + numero (53-74); se il controllo modulo 97 fallisce resta vuoto.
    private static ContoCorrente LeggiConto(string riga61, string codice)
    {
        var iban = (Campo(riga61, 100, 103) + Campo(riga61, 52, 52) + codice).Replace(" ", "");
        return new ContoCorrente(
            Codice: codice,
            Iban: IbanValido(iban) ? iban : "",
            Abi: Campo(riga61, 53, 57),
            Divisa: Campo(riga61, 75, 77).Trim(),
            Nome: "");
    }

    // tabella del carattere di controllo (CIN) del conto italiano: valore dei caratteri in posizione dispari
    // (prima, terza...), per le cifre da 0 a 9 e per le lettere da A a Z (le cifre valgono come A..J)
    private static readonly int[] CinDispari =
        [1, 0, 5, 7, 9, 13, 15, 17, 19, 21, 2, 4, 18, 20, 11, 3, 6, 8, 12, 14, 16, 10, 22, 25, 24, 23];

    /// <summary>L'IBAN italiano che corrisponde a un codice di conto dei file CBI (ABI + CAB + numero, 22
    /// caratteri): il CIN si calcola da ABI, CAB e numero, le cifre di controllo con il modulo 97. Null se il
    /// codice non è di quel tipo. Serve a proporre l'IBAN quando il file non lo dà (dal 12/11): l'utente lo
    /// conferma.</summary>
    public static string? IbanDalCodice(string codice)
    {
        codice = codice.ToUpperInvariant();
        if (!CodiceItaliano(codice)) return null;

        int Valore(char c) => char.IsAsciiDigit(c) ? c - '0' : c - 'A';
        var somma = 0;
        for (var i = 0; i < codice.Length; i++)
            somma += i % 2 == 0 ? CinDispari[Valore(codice[i])] : Valore(codice[i]);
        var bban = (char)('A' + somma % 26) + codice;

        // con le cifre di controllo "00" il resto della divisione per 97 dà quelle giuste: 98 - resto
        int resto = 0;
        foreach (var c in bban + "IT00")
        {
            var valore = char.IsAsciiDigit(c) ? c - '0' : c - 'A' + 10;
            resto = (valore > 9 ? resto * 100 + valore : resto * 10 + valore) % 97;
        }
        var iban = $"IT{98 - resto:00}{bban}";
        return IbanValido(iban) ? iban : null;
    }

    /// <summary>Il messaggio per l'utente se l'IBAN scritto non va bene per il conto con quel codice; null se
    /// va bene. Per un conto italiano (codice di 22 caratteri) l'IBAN deve finire con il codice.</summary>
    public static string? ErroreIbanDelConto(string iban, string codice)
    {
        if (!IbanValido(iban)) return "Non è un IBAN valido";
        if (CodiceItaliano(codice) && !(iban.StartsWith("IT") && iban.Length == 27 && iban[5..] == codice))
            return "Non è l'IBAN di questo conto: dopo i primi cinque caratteri devono venire ABI, CAB e numero del conto";
        return null;
    }

    /// <summary>Vero per il codice di un conto italiano: ABI e CAB (dieci cifre) e il numero del conto (dodici
    /// caratteri). Il codice di un conto straniero dei file XML è l'IBAN intero, che comincia con due lettere,
    /// anche quando è lungo 22 caratteri come quelli tedeschi.</summary>
    public static bool CodiceItaliano(string codice) =>
        codice.Length == 22 && codice[..10].All(char.IsAsciiDigit) && codice.All(char.IsAsciiLetterOrDigit);

    internal static bool IbanValido(string iban)
    {
        if (iban.Length < 15 || iban.Length > 34 || !iban.All(char.IsAsciiLetterOrDigit))
            return false;

        // si spostano i primi 4 caratteri in fondo, le lettere diventano numeri (A = 10 ... Z = 35)
        // e il resto della divisione per 97 deve essere 1
        int resto = 0;
        foreach (var c in iban[4..] + iban[..4])
        {
            var valore = char.IsAsciiDigit(c) ? c - '0' : char.ToUpperInvariant(c) - 'A' + 10;
            resto = (valore > 9 ? resto * 100 + valore : resto * 10 + valore) % 97;
        }
        return resto == 1;
    }

    // posizioni 1-based, estremi inclusi; tollera righe più corte
    private static string Campo(string riga, int da, int a)
    {
        if (riga.Length < da) return "";
        return riga.Substring(da - 1, Math.Min(a, riga.Length) - da + 1);
    }

    private static DateOnly Data(string ggmmaa) =>
        new(2000 + int.Parse(ggmmaa.Substring(4, 2)),
            int.Parse(ggmmaa.Substring(2, 2)),
            int.Parse(ggmmaa.Substring(0, 2)));

    private static DateOnly? TryData(string ggmmaa)
    {
        try { return ggmmaa.Length == 6 ? Data(ggmmaa) : null; }
        catch (Exception ex) when (ex is FormatException or ArgumentException) { return null; }
    }

    // le date dei 63 strutturati hanno l'anno a quattro cifre (GGMMAAAA)
    private static DateOnly? TryDataEstesa(string ggmmaaaa) =>
        DateOnly.TryParseExact(ggmmaaaa, "ddMMyyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var data) ? data : null;

    // segno: D = addebito (negativo), C = accredito (positivo)
    private static decimal Importo(string segno, string valore)
    {
        var importo = decimal.Parse(valore, NumberStyles.AllowDecimalPoint, Italiano);
        return segno == "D" ? -importo : importo;
    }

    private static string Pulisci(string testo) => Regex.Replace(testo, @"\s+", " ").Trim();
}
