using AxExtend.Interface;
using AxPeg.Services;
using Moq;
using System.Xml.Linq;
using Xunit;

namespace AxPeg.Tests;

public class SBPegRestServiceTests
{
    [Fact]
    public void RemoveSplitCharAndMakeValidJsonStr_replaces_only_legacy_split_delimiters()
    {
        var service = new SBPegRestService(new Mock<IAxExtend>().Object);

        string result = service.RemoveSplitCharAndMakeValidJsonStr("{\"one\":1}*$*{\"two\":2}#$#{\"three\":3}^~");

        Assert.Equal("{\"one\":1,\"two\":2,\"three\":3}^~", result);
    }

    [Fact]
    public void MakeValidJsonString_uses_legacy_quote_placeholder()
    {
        var service = new SBPegRestService(new Mock<IAxExtend>().Object);

        string result = service.MakeValidJsonString("  a\"b  ");

        Assert.Equal("a^^dqb", result);
    }

    [Fact]
    public async Task ConvertJSONToXMLDocAsync_preserves_legacy_transaction_data_shape()
    {
        var service = new SBPegRestService(new Mock<IAxExtend>().Object);
        const string input = """
            {
              "transaction": {
                "transid": "sales",
                "recordid": "42",
                "recdata": [{ "dc1": [{ "rowno": "0", "text": "header", "columns": { "name": { "text": "Ada", "datatype": "c" }, "amount": "10" } }] }],
                "changedrows": { "dc1": "0" }
              },
              "connection": { "database": "app" }
            }
            """;

        string xml = await service.ConvertJSONToXMLDocAsync(input);
        XElement transaction = XElement.Parse(xml);

        Assert.Equal("transaction", transaction.Name.LocalName);
        Assert.Equal("sales", transaction.Attribute("transid")?.Value);
        Assert.Equal("42", transaction.Attribute("recordid")?.Value);
        Assert.Equal("app", transaction.Element("connection")?.Element("database")?.Value);
        Assert.Equal("header", transaction.Element("data")?.Element("dc1")?.Value);
        Assert.Equal("0", transaction.Element("data")?.Element("name")?.Attribute("rowno")?.Value);
        Assert.Equal("Ada", transaction.Element("data")?.Element("name")?.Value);
        Assert.Equal("c", transaction.Element("data")?.Element("name")?.Attribute("datatype")?.Value);
        Assert.Equal("10", transaction.Element("data")?.Element("amount")?.Value);
        Assert.Equal("0", transaction.Element("changedrows")?.Element("dc1")?.Value);
        Assert.NotNull(transaction.Element("axprops"));
    }
}
