using AxExtend.Interface;
using AxPeg.Services;
using Moq;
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
}
