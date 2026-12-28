using System.IO;
using System.Text;
using EasyCashFlow.Services;
using Xunit;

namespace EasyCashFlow.Tests;

public class CbiXmlParserTests
{
    [Fact]
    public void Leggi_EsempioXml_ImportaDueContiSenzaAvvisiNeScarti()
    {
        using var flusso = File.OpenRead(DatiSuDiscoFixture.PercorsoEsempio("esempio-cbi-due-conti.xml"));
        var risultato = new CbiXmlParser(new LogService()).Leggi(flusso);

        Assert.Equal(2, risultato.Conti.Count);
        Assert.NotEmpty(risultato.Movimenti);
        Assert.NotEmpty(risultato.Saldi);
        Assert.Empty(risultato.Scartati);
        Assert.Empty(risultato.Avvisi);
    }

    [Fact]
    public void Leggi_XmlNonCbi_LanciaFileNonCbiException()
    {
        using var flusso = new MemoryStream(Encoding.UTF8.GetBytes("<root><hello>world</hello></root>"));

        Assert.Throws<FileNonCbiException>(() => new CbiXmlParser(new LogService()).Leggi(flusso));
    }

    [Fact]
    public void Leggi_IgnoraMovimentiNonContabilizzati()
    {
        const string xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <CBIDlyStmtReqLogMsg>
              <Stmt>
                <Acct>
                  <Id><IBAN>IT60X0542811101000000123456</IBAN></Id>
                  <Ccy>EUR</Ccy>
                </Acct>
                <Bal>
                  <Tp><CdOrPrtry><Cd>OPBD</Cd></CdOrPrtry></Tp>
                  <Amt Ccy="EUR">1000.00</Amt>
                  <CdtDbtInd>CRDT</CdtDbtInd>
                  <Dt><Dt>2026-11-01</Dt></Dt>
                </Bal>
                <Bal>
                  <Tp><CdOrPrtry><Cd>CLBD</Cd></CdOrPrtry></Tp>
                  <Amt Ccy="EUR">1100.00</Amt>
                  <CdtDbtInd>CRDT</CdtDbtInd>
                  <Dt><Dt>2026-11-01</Dt></Dt>
                </Bal>
                <TxsSummry>
                  <TtlNtries>
                    <NbOfNtries>2</NbOfNtries>
                    <Sum>150.00</Sum>
                    <TtlNetNtryAmt>50.00</TtlNetNtryAmt>
                    <CdtDbtInd>CRDT</CdtDbtInd>
                  </TtlNtries>
                </TxsSummry>
                <Ntry>
                  <Amt Ccy="EUR">100.00</Amt>
                  <CdtDbtInd>CRDT</CdtDbtInd>
                  <Sts>BOOK</Sts>
                  <BookgDt><Dt>2026-11-01</Dt></BookgDt>
                  <ValDt><Dt>2026-11-01</Dt></ValDt>
                  <AcctSvcrRef>REFBOOK01</AcctSvcrRef>
                  <BkTxCd><Prtry><Cd>4800</Cd></Prtry></BkTxCd>
                  <AddtlNtryInf>Bonifico contabilizzato</AddtlNtryInf>
                </Ntry>
                <Ntry>
                  <Amt Ccy="EUR">50.00</Amt>
                  <CdtDbtInd>DBIT</CdtDbtInd>
                  <Sts>PDNG</Sts>
                  <BookgDt><Dt>2026-11-01</Dt></BookgDt>
                  <ValDt><Dt>2026-11-01</Dt></ValDt>
                  <AcctSvcrRef>REFPDNG01</AcctSvcrRef>
                  <BkTxCd><Prtry><Cd>4300</Cd></Prtry></BkTxCd>
                  <AddtlNtryInf>Pagamento prenotato</AddtlNtryInf>
                </Ntry>
              </Stmt>
            </CBIDlyStmtReqLogMsg>
            """;

        using var flusso = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        var risultato = new CbiXmlParser(new LogService()).Leggi(flusso);

        var movimento = Assert.Single(risultato.Movimenti);
        Assert.Equal("REFBOOK01", movimento.Riferimento);
        Assert.Equal(100.00m, movimento.Importo);
        Assert.Empty(risultato.Scartati);
        var avviso = Assert.Single(risultato.Avvisi);
        Assert.Contains("non ancora contabilizzati", avviso);
    }

    [Fact]
    public void Leggi_GiornateInOrdineInverso_NonGeneraFalsiAvvisi()
    {
        const string xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <CBIDlyStmtReqLogMsg>
              <Stmt>
                <Acct>
                  <Id><IBAN>IT60X0542811101000000123456</IBAN></Id>
                  <Ccy>EUR</Ccy>
                </Acct>
                <Bal>
                  <Tp><CdOrPrtry><Cd>OPBD</Cd></CdOrPrtry></Tp>
                  <Amt Ccy="EUR">1100.00</Amt>
                  <CdtDbtInd>CRDT</CdtDbtInd>
                  <Dt><Dt>2026-11-02</Dt></Dt>
                </Bal>
                <Bal>
                  <Tp><CdOrPrtry><Cd>CLBD</Cd></CdOrPrtry></Tp>
                  <Amt Ccy="EUR">1080.00</Amt>
                  <CdtDbtInd>CRDT</CdtDbtInd>
                  <Dt><Dt>2026-11-02</Dt></Dt>
                </Bal>
                <TxsSummry>
                  <TtlNtries>
                    <NbOfNtries>1</NbOfNtries>
                    <Sum>20.00</Sum>
                    <TtlNetNtryAmt>20.00</TtlNetNtryAmt>
                    <CdtDbtInd>DBIT</CdtDbtInd>
                  </TtlNtries>
                </TxsSummry>
                <Ntry>
                  <Amt Ccy="EUR">20.00</Amt>
                  <CdtDbtInd>DBIT</CdtDbtInd>
                  <Sts>BOOK</Sts>
                  <BookgDt><Dt>2026-11-02</Dt></BookgDt>
                  <ValDt><Dt>2026-11-02</Dt></ValDt>
                  <AcctSvcrRef>RIF2</AcctSvcrRef>
                  <BkTxCd><Prtry><Cd>4300</Cd></Prtry></BkTxCd>
                  <AddtlNtryInf>POS</AddtlNtryInf>
                </Ntry>
              </Stmt>
              <Stmt>
                <Acct>
                  <Id><IBAN>IT60X0542811101000000123456</IBAN></Id>
                  <Ccy>EUR</Ccy>
                </Acct>
                <Bal>
                  <Tp><CdOrPrtry><Cd>OPBD</Cd></CdOrPrtry></Tp>
                  <Amt Ccy="EUR">1000.00</Amt>
                  <CdtDbtInd>CRDT</CdtDbtInd>
                  <Dt><Dt>2026-11-01</Dt></Dt>
                </Bal>
                <Bal>
                  <Tp><CdOrPrtry><Cd>CLBD</Cd></CdOrPrtry></Tp>
                  <Amt Ccy="EUR">1100.00</Amt>
                  <CdtDbtInd>CRDT</CdtDbtInd>
                  <Dt><Dt>2026-11-01</Dt></Dt>
                </Bal>
                <TxsSummry>
                  <TtlNtries>
                    <NbOfNtries>1</NbOfNtries>
                    <Sum>100.00</Sum>
                    <TtlNetNtryAmt>100.00</TtlNetNtryAmt>
                    <CdtDbtInd>CRDT</CdtDbtInd>
                  </TtlNtries>
                </TxsSummry>
                <Ntry>
                  <Amt Ccy="EUR">100.00</Amt>
                  <CdtDbtInd>CRDT</CdtDbtInd>
                  <Sts>BOOK</Sts>
                  <BookgDt><Dt>2026-11-01</Dt></BookgDt>
                  <ValDt><Dt>2026-11-01</Dt></ValDt>
                  <AcctSvcrRef>RIF1</AcctSvcrRef>
                  <BkTxCd><Prtry><Cd>4800</Cd></Prtry></BkTxCd>
                  <AddtlNtryInf>Bonifico</AddtlNtryInf>
                </Ntry>
              </Stmt>
            </CBIDlyStmtReqLogMsg>
            """;

        using var flusso = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        var risultato = new CbiXmlParser(new LogService()).Leggi(flusso);

        Assert.Equal(2, risultato.Movimenti.Count);
        Assert.Empty(risultato.Avvisi);
        Assert.True(risultato.FuoriPeriodo is null || risultato.FuoriPeriodo.Count == 0);
    }

    [Fact]
    public void Leggi_MovimentoFuoriPeriodoAllInizio_VieneSegnalato()
    {
        const string xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <CBIDlyStmtReqLogMsg>
              <Stmt>
                <Acct>
                  <Id><IBAN>IT60X0542811101000000123456</IBAN></Id>
                  <Ccy>EUR</Ccy>
                </Acct>
                <Bal>
                  <Tp><CdOrPrtry><Cd>OPBD</Cd></CdOrPrtry></Tp>
                  <Amt Ccy="EUR">1000.00</Amt>
                  <CdtDbtInd>CRDT</CdtDbtInd>
                  <Dt><Dt>2026-11-01</Dt></Dt>
                </Bal>
                <Bal>
                  <Tp><CdOrPrtry><Cd>CLBD</Cd></CdOrPrtry></Tp>
                  <Amt Ccy="EUR">1075.00</Amt>
                  <CdtDbtInd>CRDT</CdtDbtInd>
                  <Dt><Dt>2026-11-01</Dt></Dt>
                </Bal>
                <Ntry>
                  <Amt Ccy="EUR">100.00</Amt>
                  <CdtDbtInd>CRDT</CdtDbtInd>
                  <Sts>BOOK</Sts>
                  <BookgDt><Dt>2026-11-01</Dt></BookgDt>
                  <ValDt><Dt>2026-11-01</Dt></ValDt>
                  <AcctSvcrRef>RIF1</AcctSvcrRef>
                  <BkTxCd><Prtry><Cd>4800</Cd></Prtry></BkTxCd>
                  <AddtlNtryInf>Bonifico</AddtlNtryInf>
                </Ntry>
              </Stmt>
            </CBIDlyStmtReqLogMsg>
            """;

        using var flusso = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        var risultato = new CbiXmlParser(new LogService()).Leggi(flusso);

        Assert.NotNull(risultato.FuoriPeriodo);
        var segnalazione = Assert.Single(risultato.FuoriPeriodo!);
        Assert.Equal(-25m, segnalazione.Mancante);
        Assert.False(segnalazione.Salto);
    }
}
