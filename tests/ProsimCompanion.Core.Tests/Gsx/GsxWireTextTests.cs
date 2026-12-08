using System.Text.Json.Nodes;
using ProsimCompanion.Gsx.Protocol;
using Xunit;

namespace ProsimCompanion.Core.Tests.Gsx;

/// <summary>The wire trace's copy of a frame carries no base64 (2026-12-08): each data URI is
/// replaced by its type and size. Frame shapes from GSX manual 4.1.2 p.272 §8.2, p.273 §8.5/§8.7.</summary>
public sealed class GsxWireTextTests
{
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII="; // 68 bytes

    [Fact]
    public void AShortIcon_BecomesItsTypeAndSize()
        => Assert.Equal(
            """{"path":"/commandIcons","value":{"RESTART_COUATL":"data:image/png(3 bytes)"}}""",
            GsxWireText.StripDataUris("""{"path":"/commandIcons","value":{"RESTART_COUATL":"data:image/png;base64,QUJD"}}"""));

    [Fact]
    public void ALongIcon_BecomesItsTypeAndDecodedSize()
    {
        var data = Convert.ToBase64String(new byte[30_000]); // 40 000 characters of base64
        var frame = """{"v":1,"type":"patch","path":"/menu","value":{"title":"Activate Services at LIML/Linate","entries":["Request Refueling"],"icons":["data:image/png;base64,"""
            + data
            + "\"]}}";

        var traced = GsxWireText.StripDataUris(frame);

        Assert.Equal(
            """{"v":1,"type":"patch","path":"/menu","value":{"title":"Activate Services at LIML/Linate","entries":["Request Refueling"],"icons":["data:image/png(30000 bytes)"]}}""",
            traced);
        Assert.True(traced.Length < 200);
    }

    [Theory]
    [InlineData("QQ==", 1)]
    [InlineData("QUI=", 2)]
    [InlineData("QUJD", 3)]
    [InlineData("", 0)]
    public void Size_IsTheDecodedByteCount(string base64, int bytes)
        => Assert.Equal($"\"data:image/png({bytes} bytes)\"", GsxWireText.StripDataUris($"\"data:image/png;base64,{base64}\""));

    [Fact]
    public void TwoInOneFrame_AndTheEmptySlots_AreEachHandled()
    {
        var frame = $$"""{"icons":["data:image/png;base64,{{Png}}","","data:image/png;base64,QUJD"],"iconsSvg":["data:image/svg+xml;base64,PHN2Zy8+","",""],"iconWide":[false,false,true]}""";

        var traced = GsxWireText.StripDataUris(frame);

        Assert.Equal(
            """{"icons":["data:image/png(68 bytes)","","data:image/png(3 bytes)"],"iconsSvg":["data:image/svg+xml(6 bytes)","",""],"iconWide":[false,false,true]}""",
            traced);
        Assert.NotNull(JsonNode.Parse(traced)); // still JSON
    }

    [Fact]
    public void AUriInsideStatusHtml_KeepsTheEscapedQuotesAroundIt()
    {
        // statusHtml is HTML in a JSON string: the attribute quotes arrive as \" (p.273 §8.7).
        var frame = """{"path":"/statusHtml","value":"<div class=\"status-line\"><img src=\"data:image/svg+xml;base64,PHN2Zy8+\"> Refuelling</div>"}""";

        var traced = GsxWireText.StripDataUris(frame);

        Assert.Equal(
            """{"path":"/statusHtml","value":"<div class=\"status-line\"><img src=\"data:image/svg+xml(6 bytes)\"> Refuelling</div>"}""",
            traced);
        Assert.Equal(
            "<div class=\"status-line\"><img src=\"data:image/svg+xml(6 bytes)\"> Refuelling</div>",
            JsonNode.Parse(traced)!["value"]!.GetValue<string>());
    }

    [Fact]
    public void EscapedSlashes_AndMimeParameters_AreUnderstood()
        => Assert.Equal(
            "\"data:image/svg+xml(3 bytes)\" \"data:image/png(3 bytes)\"",
            GsxWireText.StripDataUris("\"data:image/svg+xml;charset=utf-8;base64,QUJD\" \"data:image/png;base64,QU\\/D\""));

    [Theory]
    [InlineData("""{"v":1,"type":"result","id":"c-17","ok":true}""")]
    [InlineData("""{"v":1,"type":"event","topic":"engine","gsxRunning":false,"restarting":true}""")]
    [InlineData("""{"path":"/message","value":{"text":"see data:image/png in the manual; base64, they say","visible":true}}""")]
    [InlineData("""{"value":"data:image/svg+xml,%3Csvg%2F%3E"}""")] // not base64: left alone
    [InlineData("")]
    public void TextWithoutABase64DataUri_IsUnchanged(string frame)
        => Assert.Same(frame, GsxWireText.StripDataUris(frame));
}
