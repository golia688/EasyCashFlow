using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EasyCashFlow.Models;

namespace EasyCashFlow.Services;

public class ImportazioneService
{
    /// <summary>Il nome del pulsante e della voce di menu che importano un file (dal 09/11 "Importa
    /// movimenti", prima "Importa file CBI o XML"), e il tooltip con i formati che accetta.</summary>
    public const string NomePulsante = "Importa movimenti";
    public const string FormatiAccettati = "Formato CBI (testo o XML) o formato Excel";

    private readonly CbiParser _parser;
    private readonly CbiXmlParser _parserXml;
    private readonly DatabaseService _database;
    private readonly SelettoreFile _selettore;
    private readonly LogService _log;

    /// <summary>Scatta al termine di ogni importazione (riuscita o no).</summary>
    public event Action<EsitoImportazione>? ImportCompletato;

    /// <summary>Vero dalla scelta del file alla fine dell'importazione: intanto il programma non si
    /// blocca per inattività (BloccoService).</summary>
    public bool InCorso { get; private set; }

    public ImportazioneService(CbiParser parser, CbiXmlParser parserXml, DatabaseService database, SelettoreFile selettore, LogService log)
    {
        _parser = parser;
        _parserXml = parserXml;
        _database = database;
        _selettore = selettore;
        _log = log;
    }

    /// <summary>Chiede il file e lo importa. Restituisce null se l'utente non sceglie niente, se annulla
    /// l'abbinamento delle colonne di un file Excel o se un'importazione è già in corso; fileScelto riceve il
    /// nome del file appena scelto, così la finestra di importazione può mostrarlo mentre lavora. Per un file
    /// Excel chiediAbbinamento apre la finestra in cui l'utente abbina le colonne e sceglie il conto (null se
    /// annulla). Per i conti di un file CBI o XML senza un IBAN valido chiediIban apre la finestra in cui
    /// l'utente lo scrive (dal 12/11 l'IBAN è obbligatorio): restituisce l'IBAN per codice del conto, o null se
    /// annulla, e allora non si salva niente. L'esito va anche a chi è iscritto a ImportCompletato.</summary>
    public async Task<EsitoImportazione?> ImportaDaFileAsync(Action<string>? fileScelto = null,
        Func<string, TabellaExcel, Task<RichiestaExcel?>>? chiediAbbinamento = null,
        Func<string, IReadOnlyList<ContoCorrente>, Task<IReadOnlyDictionary<string, string>?>>? chiediIban = null)
    {
        if (InCorso) return null;
        InCorso = true;
        try
        {
            return await ScegliEImporta(fileScelto, chiediAbbinamento, chiediIban);
        }
        finally
        {
            InCorso = false;
        }
    }

    private async Task<EsitoImportazione?> ScegliEImporta(Action<string>? fileScelto,
        Func<string, TabellaExcel, Task<RichiestaExcel?>>? chiediAbbinamento,
        Func<string, IReadOnlyList<ContoCorrente>, Task<IReadOnlyDictionary<string, string>?>>? chiediIban)
    {
        _log.Debug("Importazione: apertura della finestra di selezione del file");

        var percorso = await _selettore.ScegliFileCbiAsync();
        if (percorso is null)
        {
            _log.Trace("Importazione annullata dall'utente (nessun file scelto)");
            return null;
        }

        var nomeFile = Path.GetFileName(percorso);
        _log.Info($"Importazione avviata: {nomeFile}");
        fileScelto?.Invoke(nomeFile);

        EsitoImportazione esito;
        try
        {
            // un file Excel si legge prima, per mostrare le sue colonne nella finestra di abbinamento
            RichiestaExcel? richiesta = null;
            var formato = await Task.Run(() => Formati.Riconosci(percorso));
            _log.Debug($"Formato del file: {formato}");
            if (formato == FormatoExport.Excel)
            {
                var tabella = await Task.Run(() => LettoreTabelle.Leggi(percorso));
                _log.Debug($"File Excel letto come {tabella.Tipo}: {tabella.Righe.Count} righe, {tabella.Colonne} colonne");
                richiesta = chiediAbbinamento is null ? null : await chiediAbbinamento(nomeFile, tabella);
                if (richiesta is null)
                {
                    _log.Info($"Importazione di {nomeFile} annullata dall'utente nell'abbinamento delle colonne");
                    return null;
                }
            }
            var cronometro = Stopwatch.StartNew();
            var (letto, rifiuto) = await Task.Run(() => Leggi(percorso, nomeFile, formato, richiesta));
            if (rifiuto is not null)
                esito = rifiuto;
            else
            {
                // l'IBAN è obbligatorio per ogni conto (dal 12/11): se il file non lo dà, lo scrive l'utente
                // prima che si salvi qualcosa; un file Excel lo ha già dalla sua finestra
                var senzaIban = richiesta is null ? ContiSenzaIban(letto!) : [];
                if (senzaIban.Count > 0)
                {
                    _log.Info($"Importazione di {nomeFile}: {senzaIban.Count} conti senza un IBAN valido nel file, chiesto all'utente");
                    var scritti = chiediIban is null ? null : await chiediIban(nomeFile, senzaIban);
                    if (scritti is null)
                    {
                        _log.Info($"Importazione di {nomeFile} annullata dall'utente alla richiesta dell'IBAN: nessun movimento caricato");
                        return null;
                    }
                    letto = letto! with
                    {
                        Conti = letto.Conti.Select(c => scritti.TryGetValue(c.Codice, out var iban) ? c with { Iban = iban } : c).ToList()
                    };
                }
                esito = await Task.Run(() => Salva(letto!, nomeFile, formato, richiesta, cronometro));
            }
        }
        catch (FileNonCbiException ex)
        {
            // il controllo formale del lettore ha fermato tutto prima del database: il messaggio è già per l'utente
            _log.Errore($"Importazione di {nomeFile} rifiutata, nessun movimento caricato: {ex.Message}");
            esito = new EsitoImportazione(nomeFile, 0, 0, 0, 0, Array.Empty<string>(), _log.NomeFileCorrente, ex.Message);
        }
        catch (Exception ex)
        {
            _log.Errore($"Importazione di {nomeFile} non riuscita: nessun movimento è stato caricato", ex);
            esito = new EsitoImportazione(nomeFile, 0, 0, 0, 0, Array.Empty<string>(),
                _log.NomeFileCorrente, $"Importazione non riuscita: {ex.Message}");     // per l'utente: completo
        }

        ImportCompletato?.Invoke(esito);
        return esito;
    }

    // i conti del file che restano senza IBAN: senza un IBAN valido nel file e senza uno già salvato
    private List<ContoCorrente> ContiSenzaIban(RisultatoImportCbi letto)
    {
        var registrati = _database.ElencoConti().ToDictionary(c => c.Codice, c => c.Iban);
        return letto.Conti.Where(c => c.Iban == "" && registrati.GetValueOrDefault(c.Codice, "") == "").ToList();
    }

    // Legge il file e fa i controlli che lo rifiutano senza salvare niente: restituisce i dati letti oppure
    // l'esito con il motivo del rifiuto
    private (RisultatoImportCbi? Letto, EsitoImportazione? Rifiuto) Leggi(string percorso, string nomeFile,
        FormatoExport formato, RichiestaExcel? richiesta)
    {
        if (_log.TraceAttivo)
        {
            var info = new FileInfo(percorso);
            _log.Trace($"File: {Mascherato.Percorso(percorso)} ({info.Length:N0} byte, modificato il {info.LastWriteTime:dd/MM/yyyy HH:mm:ss})");
        }
        RisultatoImportCbi letto;
        if (richiesta is not null)
        {
            // le causali scelte dall'utente per descrizione valgono per i movimenti del file
            letto = ExcelParser.Leggi(richiesta, new CausaliImparate(_database.CausaliImparate()),
                _log.TraceAttivo ? _log.Trace : null);
            _log.Debug($"Excel: {letto.Movimenti.Count} movimenti, {letto.Scartati.Count} righe non valide, {letto.Saldi.Count} saldi giornalieri");
        }
        else if (formato == FormatoExport.Xml)
        {
            using var flusso = File.OpenRead(percorso);
            letto = _parserXml.Leggi(flusso, _database.DescrizioniBreviDellaCausale);
        }
        else
        {
            _log.Debug("Codifica di lettura: Latin1");
            letto = _parser.Leggi(File.ReadLines(percorso, Encoding.Latin1));
        }

        if (letto.Saldi.Count == 0 && letto.Movimenti.Count == 0 && richiesta is not null)
        {
            _log.Errore($"Importazione di {nomeFile}: nessun movimento riconosciuto con le colonne scelte");
            return (null, new EsitoImportazione(nomeFile, 0, 0, 0, letto.Scartati.Count, letto.Avvisi, _log.NomeFileCorrente,
                "Con le colonne scelte non si è riconosciuto nessun movimento: controlla la riga delle intestazioni e le colonne di data e importo.",
                RigheNonValide: letto.Scartati.Count));
        }

        if (letto.Saldi.Count == 0 && letto.Movimenti.Count == 0)
        {
            _log.Errore($"Importazione di {nomeFile}: nessuna giornata riconosciuta, il file non sembra un export CBI valido");
            return (null, new EsitoImportazione(nomeFile, 0, 0, 0, letto.Scartati.Count, letto.Avvisi,
                _log.NomeFileCorrente, "Nessuna giornata riconosciuta: il file non sembra un export CBI valido, di testo o XML."));
        }

        // un conto si importa sempre con lo stesso tipo di file (dal 10/11): file CBI o XML, oppure Excel. I due
        // hanno riferimenti diversi, e lo stesso movimento verrebbe contato due volte
        if (ContoDiUnAltroFormato(letto, formato) is { } errore)
        {
            _log.Errore($"Importazione di {nomeFile} rifiutata: {errore}");
            return (null, new EsitoImportazione(nomeFile, 0, 0, 0, 0, Array.Empty<string>(), _log.NomeFileCorrente, errore));
        }

        return (letto, null);
    }

    // Salva conti, movimenti e saldi letti dal file e registra l'importazione
    private EsitoImportazione Salva(RisultatoImportCbi letto, string nomeFile, FormatoExport formato,
        RichiestaExcel? richiesta, Stopwatch cronometro)
    {
        var avvisi = letto.Avvisi.ToList();

        // prima dei movimenti, così ogni movimento salvato ha il suo conto registrato
        _database.RegistraConti(letto.Conti);
        if (richiesta is { ContoNuovo: true })
            _database.RinominaConto(richiesta.Conto.Codice, richiesta.Conto.Nome);
        // un conto Excel registrato senza IBAN riceve quello scritto nella finestra (obbligatorio dal 11/11)
        else if (richiesta is { Conto.Iban: not "" } &&
                 _database.ElencoConti().FirstOrDefault(c => c.Codice == richiesta.Conto.Codice) is { Iban: "" })
            _database.ImpostaIban(richiesta.Conto.Codice, richiesta.Conto.Iban);

        // la descrizione breve è un campo della banca solo nel file a 120 caratteri; nell'XML è ricavata
        var risultato = _database.InserisciMovimenti(letto.Movimenti, nomeFile, breveDellaBanca: formato == FormatoExport.Cbi);
        if (richiesta is not null)
            SalvaAbbinamento(richiesta);

        // i saldi servono all'andamento del saldo nelle analisi; rimportare un file vecchio li aggiunge
        var saldiSalvati = _database.SalvaSaldi(letto.Saldi);
        _log.Trace($"Saldi giornalieri salvati: {saldiSalvati}");

        ControllaFuoriPeriodo(letto.FuoriPeriodo, avvisi);

        var divergenti = risultato.Scartati.Count(s => s.Motivo == MotivoScarto.ContenutoDiverso);
        if (divergenti > 0)
        {
            // per l'utente è una riga del riepilogo (finestra di importazione), con la spiegazione
            _log.Avviso($"{divergenti} movimenti hanno la stessa chiave di movimenti già salvati ma un contenuto diverso (data valuta, causale o descrizione): registrati nella tabella MovimentiScartati con il nome del file ({nomeFile})");
        }

        if (risultato.DescrizioniAggiornate > 0)
        {
            _log.Info($"{risultato.DescrizioniAggiornate} movimenti erano già presenti: aggiornata la loro descrizione, ora più completa");
        }

        // il gruppo delle causali nuove viene dalla regola della loro causale CBI (GruppiEffettivi, dal 10/11)

        var giaPresenti = risultato.Scartati.Count(s => s.Motivo == MotivoScarto.GiaPresente);
        var scartati = letto.Scartati.Count + risultato.Scartati.Count;

        cronometro.Stop();
        _log.Info($"Importazione terminata: {nomeFile} - {letto.Movimenti.Count} movimenti letti, " +
                  $"{risultato.Inseriti} inseriti, {scartati} non caricati ({giaPresenti} già presenti) " +
                  $"in {cronometro.ElapsedMilliseconds} ms");

        // il periodo coperto dal file sono le sue giornate (anche quelle senza movimenti)
        var giornate = letto.Saldi.Select(s => s.Data).Concat(letto.Movimenti.Select(m => m.DataContabile)).ToList();
        DateOnly? dal = giornate.Count > 0 ? giornate.Min() : null;
        DateOnly? al = giornate.Count > 0 ? giornate.Max() : null;

        // un file Excel senza saldi ha comunque i suoi giorni di movimenti
        var numeroGiornate = richiesta is not null && letto.Saldi.Count == 0
            ? letto.Movimenti.Select(m => m.DataContabile).Distinct().Count()
            : letto.Saldi.Count;

        var esito = new EsitoImportazione(nomeFile, letto.Movimenti.Count, risultato.Inseriti,
            giaPresenti, scartati, avvisi, _log.NomeFileCorrente, null,
            Giornate: numeroGiornate, Dal: dal, Al: al, Conti: letto.Conti.Count,
            DescrizioniAggiornate: risultato.DescrizioniAggiornate, ContenutoDiverso: divergenti,
            RigheNonValide: letto.Scartati.Count);

        _database.RegistraImportazione(esito, dal, al);

        return esito;
    }

    // Le prime giornate del file che non quadrano perché la banca ha lasciato fuori i movimenti con valuta prima
    // dell'inizio dell'export (CbiParser.ControllaSaldi). Si guarda il database, con i movimenti appena salvati:
    // se la giornata lì quadra, quei movimenti erano già arrivati con un export precedente e non manca niente;
    // altrimenti l'avviso dice cosa manca, perché e come recuperarlo.
    private void ControllaFuoriPeriodo(IReadOnlyList<GiornataFuoriPeriodo>? fuoriPeriodo, List<string> avvisi)
    {
        foreach (var g in fuoriPeriodo ?? [])
        {
            var cosa = g.Mancante < 0 ? "uscite" : "entrate";
            var giorni = g.Dal == g.Al ? $"il {g.Dal:dd/MM/yyyy}" : $"dal {g.Dal:dd/MM/yyyy} al {g.Al:dd/MM/yyyy}";
            var nelDatabase = _database.SommaMovimenti(g.Conto, g.Dal, g.Al);
            _log.Trace($"Fuori periodo, conto {Mascherato.Conto(g.Conto)}, {giorni}" + (g.Salto ? " (giornate assenti dal file)" : "") +
                       $": nel file mancano {Mascherato.Importo(g.Mancante)}; nel database, con i movimenti appena salvati, " +
                       $"iniziale {Mascherato.Importo(g.Iniziale)} + movimenti {Mascherato.Importo(nelDatabase)} = " +
                       $"{Mascherato.Importo(g.Iniziale + nelDatabase)}, finale {Mascherato.Importo(g.Finale)}: " +
                       (g.Iniziale + nelDatabase == g.Finale ? "i saldi tornano, nessun avviso"
                           : $"mancano ancora {Mascherato.Importo(g.Finale - g.Iniziale - nelDatabase)}, avviso"));
            if (g.Iniziale + nelDatabase == g.Finale)
            {
                _log.Info($"Conto {Mascherato.Conto(g.Conto)}, {giorni}: nel file mancano {Mascherato.Importo(Math.Abs(g.Mancante))} € " +
                          $"di {cosa} con valuta prima del {g.InizioFile:dd/MM/yyyy}, ma sono già nel database: i saldi tornano");
                continue;
            }

            // giorni e importo stanno prima dei due punti: la finestra di importazione raggruppa gli avvisi con lo
            // stesso testo e li mostra come dettaglio; la data tra parentesi nel testo non conta per il gruppo
            var periodo = g.Dal == g.Al ? $"{g.Dal:dd/MM/yyyy}" : $"{g.Dal:dd/MM/yyyy} - {g.Al:dd/MM/yyyy}";
            var testo = $"Conto {{0}}, {periodo} (mancano {{1}} € di {cosa}): " +
                        (g.Salto ? "nel file mancano giornate intere e il saldo non continua. "
                                 : "i movimenti non quadrano con i saldi. ") +
                        "Probabilmente la banca ha lasciato fuori dall'export i movimenti con data valuta precedente " +
                        $"all'inizio del file ({g.InizioFile:dd/MM/yyyy}), anche se contabilizzati dopo: capita con " +
                        "pagamenti con carta, bolli e interessi. Per averli, importa un export che parta qualche giorno prima: " +
                        "i movimenti già presenti non vengono caricati due volte.";
            avvisi.Add(string.Format(testo, g.Conto, Math.Abs(g.Mancante).ToString("N2", Italiano)));
            _log.Avviso(string.Format(testo, Mascherato.Conto(g.Conto), Mascherato.Importo(Math.Abs(g.Mancante))));
        }
    }

    private static readonly System.Globalization.CultureInfo Italiano = System.Globalization.CultureInfo.GetCultureInfo("it-IT");

    // il messaggio per l'utente se il file è di un tipo diverso da quello con cui si importa un suo conto
    private string? ContoDiUnAltroFormato(RisultatoImportCbi letto, FormatoExport formato)
    {
        var formati = _database.FormatiDeiConti();
        var nomi = _database.ElencoConti().ToDictionary(c => c.Codice, c => c.Nome);
        var atteso = formato == FormatoExport.Excel ? FormatoConto.Excel : FormatoConto.Cbi;
        var diversi = letto.Movimenti.Select(m => m.Conto).Distinct()
            .Where(c => formati.GetValueOrDefault(c, FormatoConto.Nessuno) is var f && f != FormatoConto.Nessuno && f != FormatoConto.Misto && f != atteso)
            .ToList();
        if (diversi.Count == 0) return null;

        var quali = string.Join(", ", diversi.Select(c => nomi.GetValueOrDefault(c, c)));
        return formato == FormatoExport.Excel
            ? $"Il conto {quali} si importa con file CBI o XML: per non avere movimenti doppi, per questo conto continua a importare quei file."
            : $"{(diversi.Count == 1 ? "Il conto" : "I conti")} {quali} si {(diversi.Count == 1 ? "importa" : "importano")} con file Excel: " +
              "per non avere movimenti doppi, continua a importare file Excel. Se vuoi passare ai file CBI o XML, elimina il conto " +
              "(Impostazioni > Dati > Conti correnti) e reimportalo con quei file.";
    }

    // ---- abbinamenti delle colonne dei file Excel ----

    // Un abbinamento salvato: le colonne di ogni casella, la riga delle intestazioni e il conto. Si ritrova
    // dalle intestazioni del file, così la volta dopo un file della stessa banca si importa senza rifarlo.
    private record AbbinamentoSalvatoJson(int Riga, Dictionary<string, int[]> Colonne, string Conto);

    private const string PrefissoAbbinamento = "ExcelAbbinamento:";

    private static string ChiaveAbbinamento(string firma) =>
        PrefissoAbbinamento + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(firma)))[..16];

    /// <summary>L'abbinamento usato l'ultima volta per un file con le stesse intestazioni, con il codice del
    /// conto; null se non c'è. Le intestazioni si cercano alla riga salvata.</summary>
    public (AbbinamentoExcel Abbinamento, string Conto)? AbbinamentoSalvato(TabellaExcel tabella)
    {
        var impostazioni = _database.LeggiImpostazioni();
        foreach (var (chiave, valore) in impostazioni.Where(i => i.Key.StartsWith(PrefissoAbbinamento)))
        {
            try
            {
                var salvato = JsonSerializer.Deserialize<AbbinamentoSalvatoJson>(valore);
                if (salvato is null || salvato.Riga >= tabella.Righe.Count) continue;
                if (ChiaveAbbinamento(ExcelParser.Firma(tabella, salvato.Riga)) != chiave) continue;

                var colonne = salvato.Colonne
                    .Where(c => Enum.TryParse<CampoExcel>(c.Key, out _))
                    .ToDictionary(c => Enum.Parse<CampoExcel>(c.Key), c => (IReadOnlyList<int>)c.Value.Where(i => i < tabella.Colonne).ToList());
                return (new AbbinamentoExcel(salvato.Riga, colonne), salvato.Conto);
            }
            catch (JsonException ex)
            {
                _log.Avviso($"Abbinamento Excel salvato non leggibile ({chiave}): {ex.Message}");
            }
        }
        return null;
    }

    private void SalvaAbbinamento(RichiestaExcel richiesta)
    {
        var a = richiesta.Abbinamento;
        var json = JsonSerializer.Serialize(new AbbinamentoSalvatoJson(a.RigaIntestazioni,
            a.Colonne.Where(c => c.Value.Count > 0).ToDictionary(c => c.Key.ToString(), c => c.Value.ToArray()),
            richiesta.Conto.Codice));
        _database.SalvaImpostazione(ChiaveAbbinamento(ExcelParser.Firma(richiesta.Tabella, a.RigaIntestazioni)), json);
        _log.Debug("Abbinamento delle colonne salvato per i prossimi file con le stesse intestazioni");
    }
}
