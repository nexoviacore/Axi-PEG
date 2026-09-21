using System;
using System.Text;
using System.Xml.Linq;
using System.Threading.Tasks;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Linq;
using System.Xml;
using AxExtend.Interface;
using AxPeg.Services.Interfaces;
using AxPeg.Exceptions;
using Serilog;

namespace AxPeg.Services
{
    public class SBPegRestService : ISBPegRestService
    {
        private readonly IAxExtend _axExtend;

        public SBPegRestService(IAxExtend axExtend)
        {
            _axExtend = axExtend;
        }

        public async Task<string> ConnectToProjectAsync(string db)
        {
            try
            {
                Log.Information("Connecting to database project: {Db}", db);
                bool success = await _axExtend.OpenDBConnectionAsync(db);
                if (success)
                {
                    return "Connection successful";
                }
                return "Connection failed";
            }
            catch (Exception ex)
            {
                throw new DatabaseException($"Error connecting to project database: {db}", ex);
            }
        }

        public async Task<string> CloseProjectAsync()
        {
            try
            {
                Log.Information("Closing project database connection.");
                await _axExtend.CloseDBConnectionAsync();
                return "Connection closed successfully";
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Error occurred while closing project database connection.");
                return "Error closing connection";
            }
        }

        public string MakeValidJsonString(string input)
        {
            if (string.IsNullOrEmpty(input)) return string.Empty;

            // Keep the legacy placeholder token: the Pascal caller restores it
            // while building the XML/JSON response envelope.
            string result = input.Trim()
                .Replace("\r\n", "\\\\r\\\\n")
                .Replace("\n", "\\\\n")
                .Replace("\r", "\\\\r")
                .Replace("\\", "\\\\")
                .Replace("\"", "^^dq");

            return result;
        }

        public string RemoveSplitCharAndMakeValidJsonStr(string input)
        {
            if (string.IsNullOrEmpty(input)) return string.Empty;
            return input
                .Replace("}*$*{", ",")
                .Replace("}#$#{", ",");
        }

        public async Task<string> LoadXMLDataFromWSAsync(string xml)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(xml)) return string.Empty;
                var doc = XDocument.Parse(xml);
                return doc.ToString();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to load and parse XML data.");
                return string.Empty;
            }
        }

        public async Task<string> ConvertJSONToXMLDocAsync(string json)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(json)) return string.Empty;

                if (JsonNode.Parse(json) is not JsonObject jsonMain || jsonMain.Count == 0)
                {
                    return string.Empty;
                }

                var sections = jsonMain.ToList();
                var transactionValues = sections[0].Value as JsonObject ?? new JsonObject();
                var transaction = new XElement("transaction");
                foreach (var property in transactionValues)
                {
                    if (property.Value is not JsonObject && property.Value is not JsonArray)
                    {
                        transaction.SetAttributeValue(ToXmlName(property.Key), GetJsonText(property.Value));
                    }
                }

                bool containsAxProps = false;
                foreach (var section in sections.Skip(1))
                {
                    if (section.Value is not JsonObject connectionValues)
                    {
                        continue;
                    }

                    string sectionName = ToXmlName(section.Key);
                    containsAxProps |= string.Equals(section.Key, "axprops", StringComparison.OrdinalIgnoreCase);
                    var connection = new XElement(sectionName);
                    foreach (var property in connectionValues)
                    {
                        connection.Add(new XElement(ToXmlName(property.Key), GetJsonText(property.Value)));
                    }
                    transaction.Add(connection);
                }

                AddSaveDataNodes(transaction, transactionValues);
                if (!containsAxProps)
                {
                    transaction.Add(CreateDefaultAxProps());
                }

                return await Task.FromResult(new XDocument(transaction).ToString(SaveOptions.DisableFormatting));
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to convert JSON payload to XML Document format.");
                return string.Empty;
            }
        }

        private static void AddSaveDataNodes(XElement transaction, JsonObject transactionValues)
        {
            if (transactionValues["recdata"] is not JsonArray recData)
            {
                return;
            }

            var data = new XElement("data");
            data.SetAttributeValue("transid", GetJsonText(transactionValues["transid"]));
            data.SetAttributeValue("recordid", GetJsonText(transactionValues["recordid"]));

            foreach (JsonNode? recDataEntry in recData)
            {
                if (recDataEntry is not JsonObject dataContainer)
                {
                    continue;
                }

                foreach (var dataCollection in dataContainer)
                {
                    if (dataCollection.Value is not JsonArray rows)
                    {
                        continue;
                    }

                    foreach (JsonNode? rowNode in rows)
                    {
                        if (rowNode is not JsonObject rowValues)
                        {
                            continue;
                        }

                        string rowNo = GetJsonText(rowValues["rowno"]);
                        var dataCollectionNode = new XElement(ToXmlName(dataCollection.Key), GetJsonText(rowValues["text"]));
                        dataCollectionNode.SetAttributeValue("rowno", rowNo);
                        data.Add(dataCollectionNode);

                        if (rowValues["columns"] is not JsonObject columns)
                        {
                            continue;
                        }

                        foreach (var column in columns)
                        {
                            var columnNode = new XElement(ToXmlName(column.Key));
                            columnNode.SetAttributeValue("rowno", rowNo);
                            if (column.Value is JsonObject columnValues)
                            {
                                foreach (var value in columnValues)
                                {
                                    if (string.Equals(value.Key, "text", StringComparison.OrdinalIgnoreCase))
                                    {
                                        columnNode.Value = GetJsonText(value.Value);
                                    }
                                    else
                                    {
                                        columnNode.SetAttributeValue(ToXmlName(value.Key), GetJsonText(value.Value));
                                    }
                                }
                            }
                            else
                            {
                                columnNode.Value = GetJsonText(column.Value);
                            }
                            data.Add(columnNode);
                        }
                    }
                }
            }

            transaction.Add(data);
            if (transactionValues["changedrows"] is JsonObject changedRows)
            {
                var changedRowsNode = new XElement("changedrows");
                foreach (var row in changedRows)
                {
                    changedRowsNode.Add(new XElement(ToXmlName(row.Key), GetJsonText(row.Value)));
                }
                transaction.Add(changedRowsNode);
            }
        }

        private static XElement CreateDefaultAxProps() =>
            new XElement("axprops",
                new XAttribute("getfrom", " "),
                new XAttribute("setto", " "),
                new XElement("skin", "DarkBlue"),
                new XElement("login", "local"),
                new XElement("lastlogin", "oracleproject"),
                new XElement("lastusername", "admin"),
                new XElement("licenseurl", "111.93.187.30/abtsscripts"),
                new XElement("axhelp", "true"));

        private static string ToXmlName(string name) => XmlConvert.EncodeLocalName(name);

        private static string GetJsonText(JsonNode? node)
        {
            if (node is null)
            {
                return string.Empty;
            }

            if (node is JsonValue value && value.TryGetValue<string>(out string? text))
            {
                return text ?? string.Empty;
            }

            return node.ToJsonString();
        }
    }
}
