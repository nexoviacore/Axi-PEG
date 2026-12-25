using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Serilog;
using static AxPeg.Services.Peg.PegLegacy;

namespace AxPeg.Services.Storage
{
    /// <summary>
    /// Outbound and site sync routines of TStoreData: the data-exchange outbound rows
    /// (InsertinOutboundTable, CheckInsertToOutbound), the site packets of forms with a
    /// 'sendtosite' field (SendToSites, DoSend, Writepkt), and the ShowProgress and SaveList
    /// helpers. Delivery is unchanged (ADR 0011): rows are written on the caller's transaction
    /// and nothing is retried.
    /// </summary>
    public sealed partial class FormDataStore
    {
        /// <summary>SendTransid: the transaction a site packet is posted to ('sendtransid', else this one).</summary>
        public string SendTransId { get; private set; } = string.Empty;

        /// <summary>SyncAction: 'a' new, 'm' modified, 'd' deleted, 'c' cancelled.</summary>
        public string SyncAction { get; private set; } = string.Empty;

        /// <summary>ProgressBar: the desktop status panel StoreTrans reports rows to; null in the service.</summary>
        public Action<string>? ProgressBar { get; set; }

        /// <summary>
        /// The outbound half of SetTransType: IsInsertToOutbound := CheckInsertToOutbound(transtype).
        /// The constructor sets the transaction type; call this once after creating the store data.
        /// </summary>
        public async Task InitOutboundAsync() => IsInsertToOutbound = await CheckInsertToOutboundAsync(TransType);

        /// <summary>CheckInsertToOutbound: with data exchange on, the form is listed in axpexchange as outbound ('o').</summary>
        public async Task<bool> CheckInsertToOutboundAsync(string transId)
        {
            if (!Settings.AxpDataExchange)
            {
                return false;
            }

            List<DataRow> rows = await QueryAsync("select transid from " + TableIdent(CompanyName + "axpexchange")
                + " where (transid = " + Q(transId) + ") and (adxinout = 'o')");
            return rows.Count > 0;
        }

        /// <summary>
        /// InsertinOutboundTable: an unsent outbound row of the record is stamped with the user and
        /// the time; otherwise a new outbound row is added (Oracle takes its id from
        /// '&lt;schema&gt;outbound_seq'). A failed update or insert is logged and ignored.
        /// </summary>
        public async Task InsertInOutboundTableAsync(string transId, double rid)
        {
            string table = TableIdent(CompanyName + "outbound");
            List<DataRow> rows = await QueryAsync("select outboundid from " + table + " where (transid = " + Q(transId)
                + ") and (recordid = " + FloatToStr(rid) + ") and (SentOn is NULL)");
            string sql;
            if (rows.Count > 0)
            {
                // The Pascal bound modifiedon as text from the local clock (now).
                sql = "update " + table + " set username = " + Q(UserName) + ", modifiedon = " + Q(DateTimeToStr(DateTime.Now))
                    + " where outboundid = " + Num(AsString(rows[0]["outboundid"]));
            }
            else
            {
                switch (await DbTypeAsync())
                {
                    case "ms sql":
                    case "mysql":
                    case "postgre":
                        sql = "insert into " + table + " (transid, recordid, oaction, username, modifiedon, senton)"
                            + " values (" + Q(transId) + "," + FloatToStr(rid) + ",NULL," + Q(UserName) + ",NULL,NULL)";
                        break;
                    case "oracle":
                        sql = "insert into " + table + " (outboundid, transid, recordid, oaction, username, modifiedon, senton)"
                            + " values (" + TableIdent(CompanyName + "outbound_seq") + ".nextval," + Q(transId) + "," + FloatToStr(rid)
                            + ",NULL," + Q(UserName) + ",NULL,NULL)";
                        break;
                    default:
                        return;
                }
            }

            try
            {
                await ExecAsync(sql);
            }
            catch (Exception e)
            {
                Log.Error(e, "\\uStoreData\\InsertinOutboundTable - {Message}", e.Message);
            }
        }

        /// <summary>
        /// SendToSites: reads the target sites ('sendtosite') and target transaction
        /// ('sendtransid') from the form, sets the sync action and writes a packet per site.
        /// The field names are matched case-sensitively, as in the Pascal.
        /// </summary>
        private async Task SendToSitesAsync(SendOperation op)
        {
            if (!HasSendToSite)
            {
                return;
            }

            SendTransId = TransType;
            foreach (FieldRec rec in FieldList)
            {
                if (rec.FieldName == "sendtosite")
                {
                    ToSites = rec.Value;
                }
                else if (rec.FieldName == "sendtransid")
                {
                    SendTransId = rec.Value;
                }
            }

            SyncAction = op switch
            {
                SendOperation.DelTran => "d",
                SendOperation.CancelTran => "c",
                _ => NewTrans ? "a" : "m",
            };
            await DoSendAsync();
        }

        /// <summary>
        /// DoSend: '*n' sends to sites 1..n, otherwise ToSites is a comma list of site numbers.
        /// This site is skipped.
        /// </summary>
        private async Task DoSendAsync()
        {
            if (ToSites == string.Empty)
            {
                return;
            }

            if (ToSites[0] == '*')
            {
                int x = StrToIntZ(Copy(ToSites, 2, 100));
                for (int i = 1; i <= x; i++)
                {
                    if (i != SiteNo)
                    {
                        await WritePktAsync(i);
                    }
                }

                return;
            }

            for (int i = 1; ; i++)
            {
                string sno = GetNthString(ToSites, i);
                if (sno == string.Empty)
                {
                    break;
                }

                // strtoint raised on a site that is not a number.
                int site = int.Parse(sno, NumberStyles.Integer, CultureInfo.InvariantCulture);
                if (SiteNo != site)
                {
                    await WritePktAsync(site);
                }
            }
        }

        /// <summary>
        /// Writepkt: abandons the record's pending packets to the site (an existing record) and
        /// adds a SendPkts row. pktdate is the priority time string and the zero-padded site.
        /// </summary>
        private async Task WritePktAsync(int pSiteNo)
        {
            if (!NewTrans)
            {
                await ExecAsync("update sendpkts set status = 'abdn' where "
                    + " ((status ='resend')  or (status is null)) and recordid = " + FloatToStr(LastSavedRecordId)
                    + "  and tosite = " + pSiteNo.ToString(CultureInfo.InvariantCulture) + " and transid = " + Q(TransType));
            }

            int k = GetFieldIndex("ax_pktpriority", 1);
            string pktPriority = k > -1 ? FieldList[k].Value : string.Empty;
            if (pktPriority == string.Empty || pktPriority == "0")
            {
                pktPriority = "99";
            }

            Func<string, string> nowString = Settings.NowStringWithPriority
                ?? throw new NotSupportedException("gf.nowstringWithPriority is not in the sources; set FormDataStoreSettings.NowStringWithPriority to send to sites.");
            int width = Settings.LenMaxSiteNo
                ?? throw new NotSupportedException("gf.LenMaxSiteNo is not in the sources; set FormDataStoreSettings.LenMaxSiteNo to send to sites.");
            string pktDate = nowString(pktPriority) + pSiteNo.ToString(CultureInfo.InvariantCulture).PadLeft(width, '0');

            var pkt = new ModTable(this);
            pkt.Append("SendPkts");
            pkt.Submit("pktdate", pktDate, 'c');
            pkt.Submit("tosite", pSiteNo.ToString(CultureInfo.InvariantCulture), 'n');
            pkt.Submit("transid", TransType, 'c');
            pkt.Submit("username", UserName, 'c');
            pkt.Submit("action", SyncAction, 'c');
            pkt.Submit("totransid", SendTransId, 'c');
            pkt.Submit("recordid", FloatToStr(LastSavedRecordId), 'n');
            k = GetFieldIndex("ax_pktid", 1);
            pkt.Submit("pktid", k > -1 ? FieldList[k].Value : string.Empty, 's');
            pkt.Submit("pktpriority", pktPriority, 'n');
            await pkt.PostAsync(_ => Task.CompletedTask);
        }

        /// <summary>ShowProgress: shows a status line on the desktop progress panel, when there is one.</summary>
        public void ShowProgress(string cstr) => ProgressBar?.Invoke(cstr);

        /// <summary>
        /// SaveList: a debugging dump of FieldList appended to 'slist.txt' in the working folder
        /// (one line per record: name, frame, row, record id, value and its DataRows).
        /// </summary>
        public void SaveList(string source)
        {
            const string file = "slist.txt";
            var lines = new List<string>();
            if (File.Exists(file))
            {
                lines.AddRange(TextLines(File.ReadAllText(file)));
            }

            lines.Add(source);
            foreach (FieldRec rec in FieldList)
            {
                string dataRows = string.Join(",", rec.Fld?.DataRows ?? new List<int>());
                lines.Add(rec.FieldName + "," + rec.FrameNo + "," + rec.RowNo + "," + FloatToStr(rec.RecordId) + "," + rec.Value + " " + dataRows);
            }

            File.WriteAllText(file, string.Concat(lines.Select(line => line + "\r\n")));
        }

        /// <summary>gf.strtointz: the number, or 0 when the text is not one.</summary>
        private static int StrToIntZ(string value) =>
            int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int result) ? result : 0;
    }
}
