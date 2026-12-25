using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Xml.Linq;
using Serilog;
using static AxPeg.Services.Peg.PegLegacy;

namespace AxPeg.Services.Peg.Actions
{
    /// <summary>
    /// The form-save half of TAxPEGActions: SaveForm and the JSON/XML payload routines that feed
    /// the Axpert form runtime. The runtime itself (TASBDataObj, TDbCall and the SaveTrans,
    /// LoadTrans, CopyTransAndSave, EndTrans and SendMail callbacks the Pascal wired into its
    /// parser) sits behind <see cref="IPegFormRuntime"/>.
    /// </summary>
    public sealed partial class AxPegActionsEngine
    {
        private const string SavingDataServiceName = "Saving data";

        /// <summary>The sDataDef wrapper every action builds around its userdata columns.</summary>
        private static string UserDataRecData(JsonObject columns) =>
            "[ {\"axp_recid1\": [  { \"rowno\": \"001\", \"text\": \"0\", \"columns\":" + columns.ToJsonString() + "}]}]";

        /// <summary>
        /// SaveForm: opens (or reuses) the host form session for <paramref name="transId"/>, loads
        /// the record the task belongs to, submits the payload and saves it when it carries form
        /// fields. Returns the form runtime's JSON result.
        /// </summary>
        public async Task<string> SaveFormAsync(PegActionsContext ctx, JsonObject payload, string transId, string serviceCall)
        {
            string actualServiceName = ctx.ServiceName;
            ctx.ServiceName = SavingDataServiceName;
            try
            {
                if (ctx.AccessString == string.Empty)
                {
                    ctx.AccessString = "d";
                }

                // ASBDataObj.CreateAndSetDbCall when there is no dbCall or it holds another transaction.
                if (ctx.HostFormSession == null || !string.Equals(ctx.HostFormSession.TransId, transId, StringComparison.OrdinalIgnoreCase))
                {
                    ctx.HostFormSession = await _forms.CreateSessionAsync(ctx, transId);
                }

                IPegFormSession form = ctx.HostFormSession;
                ctx.Form = form;

                string recId;
                if (!ctx.AxSend)
                {
                    string keyField = J(ctx, serviceCall, "keyfield");
                    string keyValue = J(ctx, serviceCall, "keyvalue");
                    string processName = J(ctx, serviceCall, "processname");
                    ctx.GlobKeyValue = keyValue;
                    form.RegisterVar(keyField, 'c', keyValue);
                    recId = ctx.IsAmendmentProcess ? ctx.AxRecordId : await GetRecIDAsync(processName, transId, keyValue);
                }
                else
                {
                    recId = await GetRecIDUsingTaskIdAsync(J(ctx, serviceCall, "taskid"));
                }

                if (recId.Trim() == string.Empty)
                {
                    recId = "0";
                }

                if (ctx.HasTstructData)
                {
                    payload = UpdatedRecIDinJSON(payload, transId, recId) ?? payload;
                }

                if (recId != "0")
                {
                    await form.LoadDataAsync(double.Parse(recId, NumberStyles.Float, CultureInfo.InvariantCulture));
                }

                XDocument xml = ConvertJSONToXMLDoc(payload, ctx.ServiceName == SavingDataServiceName);
                bool canSave = ctx.AccessString == "e" || ctx.AccessString == "d";
                bool saveFormData = ctx.HasTstructData && !ctx.IsAmendmentProcess;
                await form.SubmitAsync(xml, canSave && saveFormData);

                string result;
                if (!canSave)
                {
                    result = "{\"error\":{\"msg\":\"Access denied for saving this transaction\",\"save\":\"failure\"}}";
                }
                else if (saveFormData)
                {
                    result = await CallValidateAndSaveAsync(ctx);
                }
                else
                {
                    // No form fields: the given values were only registered into the parser and store data.
                    result = "{\"result\":{\"msg\":\"Form data not found, so the given values registered into parser and SD.\"}}";
                }

                Log.Debug("Result : {Result}", result);
                return result;
            }
            finally
            {
                ctx.ServiceName = actualServiceName;
            }
        }

        /// <summary>
        /// Opens the host form session and loads the task's record when the request carried no
        /// userdata, so no SaveForm ran. Saves nothing.
        /// Intentional parity deviation (ADR 0007, reliability): the Pascal created dbCall only in
        /// SaveForm, so without userdata it ran on a nil dbCall: task params, next-task conditions
        /// and field lookups came back empty and AxActiveTaskParams got the request's record id. The
        /// port's form callers raise instead, which failed AxReject / AxCheck / AxForward / AxReturn
        /// (after AxForward's non-transactional writes) and left AxSkip without its next task. ARM
        /// always sends userdata ({}), so its calls see no difference.
        /// </summary>
        public async Task EnsureFormSessionAsync(PegActionsContext ctx, string serviceCall, string transId)
        {
            if (ctx.Form != null)
            {
                return;
            }

            // ASBDataObj.CreateAndSetDbCall when there is no dbCall or it holds another transaction.
            if (ctx.HostFormSession == null || !string.Equals(ctx.HostFormSession.TransId, transId, StringComparison.OrdinalIgnoreCase))
            {
                ctx.HostFormSession = await _forms.CreateSessionAsync(ctx, transId);
            }

            IPegFormSession form = ctx.HostFormSession;
            ctx.Form = form;

            string keyField = J(ctx, serviceCall, "keyfield");
            string keyValue = J(ctx, serviceCall, "keyvalue");
            string processName = J(ctx, serviceCall, "processname");
            ctx.GlobKeyValue = keyValue;
            form.RegisterVar(keyField, 'c', keyValue);

            string recId = ctx.IsAmendmentProcess ? ctx.AxRecordId : await GetRecIDAsync(processName, transId, keyValue);
            if (recId.Trim() == string.Empty)
            {
                recId = "0";
            }

            Log.Debug("EnsureFormSession: no userdata, loading record {RecId} of {TransId}", recId, transId);
            if (recId != "0")
            {
                await form.LoadDataAsync(double.Parse(recId, NumberStyles.Float, CultureInfo.InvariantCulture));
            }
        }

        /// <summary>
        /// GetSaveFormPayLoad: sets transid and recdata on the save input (moved to the end, as
        /// RemovePair + AddPair did) and wraps it as {"savedata": input}.
        /// </summary>
        public static JsonObject GetSaveFormPayLoad(JsonObject saveInput, string transId, string recData)
        {
            // The Pascal re-parented the same object; System.Text.Json needs it detached first.
            saveInput.Parent?.AsObject().Remove(saveInput.GetPropertyName());

            saveInput.Remove("transid");
            saveInput.Add("transid", transId);
            saveInput.Remove("recdata");
            saveInput.Add("recdata", JsonNode.Parse(recData));
            return new JsonObject { ["savedata"] = saveInput };
        }

        /// <summary>
        /// HasTstructData: rewrites every "dc.field" key of the userdata as "field" (moved to the
        /// end) and reports whether any of them is a field of the form. Keys without a dot are
        /// left alone and do not count.
        /// </summary>
        public static bool HasTstructData(PegActionsContext ctx, JsonObject? data, string transId)
        {
            bool result = false;
            if (data == null)
            {
                return result;
            }

            var deleteKeys = new List<string>();
            var newPairs = new List<(string Key, string Value)>();
            foreach (KeyValuePair<string, JsonNode?> pair in data)
            {
                string originalKey = pair.Key.ToLowerInvariant();
                int dotIndex = originalKey.IndexOf('.');
                if (dotIndex >= 0)
                {
                    string key = originalKey.Substring(dotIndex + 1);
                    deleteKeys.Add(originalKey);
                    newPairs.Add((key, JsonText(pair.Value)));
                    if (!result)
                    {
                        RequireStruct(ctx, "HasTstructData");
                        result = ctx.StructHasField(key);
                    }
                }
            }

            // RemovePair matched the lowercased name exactly, so mixed-case keys stayed.
            foreach (string key in deleteKeys)
            {
                data.Remove(key);
            }

            // TStringList.Values returned the first value of a repeated name; JsonObject keeps one pair per name.
            foreach (string key in newPairs.Select(pair => pair.Key).Distinct(StringComparer.Ordinal))
            {
                data[key] = newPairs.First(pair => pair.Key == key).Value;
            }

            return result;
        }

        /// <summary>
        /// UpdatedRecIDinJSON: sets savedata.recordid and the row text of recdata to the record id,
        /// then rebuilds the payload with GetSaveFormPayLoad.
        /// </summary>
        public static JsonObject? UpdatedRecIDinJSON(JsonObject? payload, string transId, string recId)
        {
            if (payload == null)
            {
                return null;
            }

            JsonObject saveData = payload["savedata"] as JsonObject
                ?? throw new InvalidOperationException("UpdatedRecIDinJSON: savedata is missing from the save payload.");
            saveData.Remove("recordid");
            saveData.Add("recordid", recId);

            string recData = saveData["recdata"]?.ToJsonString()
                ?? throw new InvalidOperationException("UpdatedRecIDinJSON: recdata is missing from the save payload.");
            recData = recData.Replace(",\"text\":\"0\",", ",\"text\":\"" + recId + "\",", StringComparison.Ordinal);
            return GetSaveFormPayLoad(saveData, transId, recData);
        }

        /// <summary>
        /// ConvertJSONToXMLDoc: the &lt;transaction&gt; document the form runtime takes. The first
        /// object's pairs become attributes; other top-level objects become child nodes; when
        /// saving, recdata becomes the &lt;data&gt; node and changedrows its own node. A default
        /// &lt;axprops&gt; node is added when the request has none.
        /// </summary>
        public static XDocument ConvertJSONToXMLDoc(JsonObject json, bool savingData)
        {
            var root = new XElement("transaction");
            List<KeyValuePair<string, JsonNode?>> topLevel = json.ToList();
            if (topLevel.Count == 0)
            {
                throw new InvalidOperationException("ConvertJSONToXMLDoc: the payload is empty.");
            }

            JsonObject current = AsObject(topLevel[0].Value, topLevel[0].Key);
            foreach (KeyValuePair<string, JsonNode?> pair in current)
            {
                root.SetAttributeValue(pair.Key, ReplaceSepcialCharsInJSON(JsonText(pair.Value)));
            }

            bool hasAxProps = false;
            for (int i = 1; i < topLevel.Count; i++)
            {
                current = AsObject(topLevel[i].Value, topLevel[i].Key);
                string nodeName = topLevel[i].Key;
                root.Add(new XElement(nodeName));
                XElement node = root.Element(nodeName)!;
                if (nodeName == "axprops")
                {
                    hasAxProps = true;
                }

                foreach (KeyValuePair<string, JsonNode?> pair in current)
                {
                    node.Add(new XElement(pair.Key, ReplaceSepcialCharsInJSON(JsonText(pair.Value))));
                }
            }

            if (savingData)
            {
                // As in the Pascal, this reads the last top-level object (savedata when it is the only one).
                root.Add(new XElement("data"));
                XElement dataNode = root.Element("data")!;
                dataNode.SetAttributeValue("transid", JsonText(Required(current, "transid")));
                dataNode.SetAttributeValue("recordid", JsonText(Required(current, "recordid")));

                JsonArray recData = Required(current, "recdata") as JsonArray
                    ?? throw new InvalidCastException("ConvertJSONToXMLDoc: recdata is not an array.");
                foreach (JsonNode? recItem in recData)
                {
                    JsonObject recObject = AsObject(recItem, "recdata");
                    KeyValuePair<string, JsonNode?> dcPair = recObject.First();
                    JsonArray rows = dcPair.Value as JsonArray
                        ?? throw new InvalidCastException($"ConvertJSONToXMLDoc: {dcPair.Key} is not an array.");
                    foreach (JsonNode? rowItem in rows)
                    {
                        JsonObject rowObject = AsObject(rowItem, dcPair.Key);
                        string rowNo = JsonText(Required(rowObject, "rowno"));
                        var dc = new XElement(dcPair.Key, new XAttribute("rowno", rowNo));
                        dc.Value = JsonText(Required(rowObject, "text"));
                        dataNode.Add(dc);

                        JsonObject columns = AsObject(Required(rowObject, "columns"), "columns");
                        foreach (KeyValuePair<string, JsonNode?> column in columns)
                        {
                            var fieldNode = new XElement(column.Key, new XAttribute("rowno", rowNo));
                            if (column.Value is JsonObject fieldObject)
                            {
                                foreach (KeyValuePair<string, JsonNode?> attribute in fieldObject)
                                {
                                    if (attribute.Key == "text")
                                    {
                                        fieldNode.Value = ReplaceSepcialCharsInJSON(JsonText(attribute.Value));
                                    }
                                    else
                                    {
                                        fieldNode.SetAttributeValue(attribute.Key, JsonText(attribute.Value));
                                    }
                                }
                            }
                            else
                            {
                                fieldNode.Value = ReplaceSepcialCharsInJSON(JsonText(column.Value));
                            }

                            dataNode.Add(fieldNode);
                        }
                    }
                }

                var changedRowsNode = new XElement("changedrows");
                root.Add(changedRowsNode);
                JsonObject first = AsObject(topLevel[0].Value, topLevel[0].Key);
                JsonObject changedRows = AsObject(Required(first, "changedrows"), "changedrows");
                foreach (KeyValuePair<string, JsonNode?> pair in changedRows)
                {
                    changedRowsNode.Add(new XElement(pair.Key, JsonText(pair.Value)));
                }
            }

            if (!hasAxProps)
            {
                root.Add(XElement.Parse(
                    "<axprops getfrom=\" \" setto=\" \"><skin>DarkBlue</skin><login>local</login><lastlogin>oracleproject</lastlogin>" +
                    "<lastusername>admin</lastusername><licenseurl>111.93.187.30/abtsscripts</licenseurl><axhelp>true</axhelp>" +
                    "</axprops>"));
            }

            return new XDocument(root);
        }

        private static JsonObject AsObject(JsonNode? node, string name) =>
            node as JsonObject ?? throw new InvalidCastException($"ConvertJSONToXMLDoc: {name} is not a JSON object.");

        /// <summary>TJSONObject.Get(name).JsonValue: the Pascal raised an access violation when the pair was missing.</summary>
        private static JsonNode? Required(JsonObject obj, string name) =>
            obj.TryGetPropertyValue(name, out JsonNode? value)
                ? value
                : throw new InvalidOperationException($"ConvertJSONToXMLDoc: '{name}' is missing from the save payload.");

        /// <summary>
        /// CallValidateAndSave: validates and saves the loaded form. PEG initiation stays off
        /// except for the final approval of an amendment.
        /// </summary>
        public Task<string> CallValidateAndSaveAsync(PegActionsContext ctx, bool splitResult = false) =>
            RequireForm(ctx, "CallValidateAndSave").ValidateAndSaveAsync(ctx.IsAmendmentProcess && ctx.IsFinalApproval, splitResult);

        // ---- Amendments --------------------------------------------------------------

        /// <summary>AcceptAmend: applies the pending amendment of the loaded record (TAxAmend).</summary>
        public Task AcceptAmendAsync(PegActionsContext ctx)
        {
            IPegFormSession form = RequireForm(ctx, "AcceptAmend");
            return _amend.AcceptAmendAsync(ctx.Struct, form, () => CallValidateAndSaveAsync(ctx), false);
        }

        /// <summary>DiscardAmend: drops the pending amendment of the loaded record (TAxAmend).</summary>
        public Task DiscardAmendAsync(PegActionsContext ctx)
        {
            IPegFormSession form = RequireForm(ctx, "DiscardAmend");
            return _amend.DiscardAmendAsync(ctx.Struct, form);
        }

        /// <summary>
        /// IsAmendmentProcess: true when the form allows amendments and the process is an active
        /// amendment process of the transaction; then sAxRecordId is read from the request.
        /// Every Pascal caller is commented out; kept under ADR 0012.
        /// </summary>
        public async Task<bool> IsAmendmentProcessAsync(PegActionsContext ctx, string processName, string transId)
        {
            if (!RequireStruct(ctx, "IsAmendmentProcess").IsAmendmentEnabled)
            {
                return false;
            }

            try
            {
                List<DataRow> rows = await QueryAsync(
                    "SELECT ppm.powner as processowner , ppm.pownerflg as processownerflg, ppm.amendment, pdv.* " +
                    " FROM AxprocessDefV2 pdv " +
                    " JOIN axpdef_peg_processmaster ppm ON pdv.processname = ppm.caption " +
                    $" WHERE lower(transid)={QL(transId)} and lower(active)='t' " +
                    $" and lower(processname)={QL(processName)} and lower(ppm.amendment)='t' ");
                if (rows.Count > 0)
                {
                    ctx.AxRecordId = J(ctx, ServiceSection(ctx), "recordid").Trim();
                    return true;
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "uAxPEG/IsAmendmentProcess");
            }

            return false;
        }

        // ---- String helpers ------------------------------------------------------------

        /// <summary>ReplaceSepcialCharsInJSON: decodes the Axpert escapes of JSON values.</summary>
        public static string ReplaceSepcialCharsInJSON(string cond) => cond
            .Replace("&perc;", "%", StringComparison.Ordinal)
            .Replace("&equalto;", "=", StringComparison.Ordinal)
            .Replace("&gt;", ">", StringComparison.Ordinal)
            .Replace("&lt;", "<", StringComparison.Ordinal)
            .Replace("&amp;", "&", StringComparison.Ordinal)
            .Replace("&apos;", "'", StringComparison.Ordinal)
            .Replace("&quot;", "\"", StringComparison.Ordinal);

        /// <summary>RemoveSplitCharAndMakeValidJsonStr: joins the '}*$*{' and '}#$#{' split results with ','.</summary>
        public static string RemoveSplitCharAndMakeValidJsonStr(string input)
        {
            if (input == string.Empty)
            {
                return input;
            }

            return input.Replace("}*$*{", ",", StringComparison.Ordinal).Replace("}#$#{", ",", StringComparison.Ordinal);
        }

        /// <summary>
        /// MakeValidJsonString: escapes line breaks, backslashes and quotes. Applied in sequence,
        /// so the backslashes of the line-break escapes are doubled again, as in the Pascal.
        /// </summary>
        public static string MakeValidJsonString(string value) => value.Trim()
            .Replace("\r\n", "\\\\r\\\\n", StringComparison.Ordinal)
            .Replace("\n", "\\\\n", StringComparison.Ordinal)
            .Replace("\r", "\\\\r", StringComparison.Ordinal)
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "^^dq", StringComparison.Ordinal);

        /// <summary>MakeValidXMLString: reverses the line-break and quote escapes of MakeValidJsonString.</summary>
        public static string MakeValidXMLString(string value) => value.Trim()
            .Replace("\\\\r\\\\n", "\r\n", StringComparison.Ordinal)
            .Replace("\\\\n", "\n", StringComparison.Ordinal)
            .Replace("\\\\r", "\r", StringComparison.Ordinal)
            .Replace("^^dq", "\"", StringComparison.Ordinal);

        /// <summary>
        /// ChangeFormatForSplitresult (used by the form runtime's CallValidateAndSave):
        /// '1' "doc-no" → '","doc":"no"'; '2' drops the first '[' and the first ']' with the
        /// character after it, then appends ','; '3' escapes quotes; '4' drops 7 leading and 8
        /// trailing characters. Any other param returns ''.
        /// </summary>
        public static string ChangeFormatForSplitresult(string str, string param)
        {
            switch (param)
            {
                case "1":
                {
                    int dash = str.IndexOf('-') + 1;
                    string docId = Copy(str, 1, dash - 1);
                    string enqNo = Copy(str, dash + 1, str.Length);
                    return "\",\"" + docId + "\":\"" + enqNo + "\"";
                }
                case "2":
                    str = DelphiDelete(str, str.IndexOf('[') + 1, 1);
                    str = DelphiDelete(str, str.IndexOf(']') + 1, 2);
                    return str + ",";
                case "3":
                    return str.Replace("\"", "\\\"", StringComparison.Ordinal);
                case "4":
                    str = DelphiDelete(str, str.Length - 7, str.Length);
                    return DelphiDelete(str, 1, 7);
                default:
                    return string.Empty;
            }
        }

        /// <summary>Delphi Delete(s, index, count): 1-based; no-op when index is outside the string.</summary>
        private static string DelphiDelete(string s, int index, int count)
        {
            if (index < 1 || index > s.Length || count <= 0)
            {
                return s;
            }

            return s.Remove(index - 1, Math.Min(count, s.Length - index + 1));
        }
    }
}
