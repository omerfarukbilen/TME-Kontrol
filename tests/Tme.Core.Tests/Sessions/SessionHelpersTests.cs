using Tme.Core.Sessions;

namespace Tme.Core.Tests.Sessions;

public class SessionHelpersTests
{
    [Theory]
    [InlineData("kicked", null, "Karşı taraf oturumu sonlandırdı")]
    [InlineData("shutdown", null, "Karşı taraf uygulamayı kapattı")]
    [InlineData("", null, "Karşı taraf oturumu kapattı")]
    [InlineData("user", "eof", "Karşı taraf oturumu kapattı")]
    [InlineData(null, "eof", "Bağlantı koptu")]
    [InlineData(null, "io", "Bağlantı koptu")]
    [InlineData(null, "data", "Bağlantı bozuldu (geçersiz veri)")]
    [InlineData(null, null, "Oturum kapatıldı")]
    public void Close_Reason_Is_Turkish(string? bye, string? error, string expected)
    {
        Exception? ex = error switch
        {
            "eof" => new EndOfStreamException("Unable to read beyond the end of the stream."),
            "io" => new IOException("An existing connection was forcibly closed by the remote host."),
            "data" => new InvalidDataException("x"),
            _ => null,
        };
        Assert.Equal(expected, CloseReasons.Describe(bye, ex));
    }

    [Fact]
    public void History_Keeps_Newest_First_Unique_And_Max_12()
    {
        var list = new List<HistoryItem>();
        var t0 = DateTimeOffset.Now;
        for (int i = 0; i < 15; i++) ConnectionHistory.Record(list, $"10.0.0.{i}", $"PC{i}", "direct", t0.AddMinutes(i));
        Assert.Equal(ConnectionHistory.MaxItems, list.Count);
        Assert.Equal("10.0.0.14", list[0].Target);
        Assert.DoesNotContain(list, x => x.Target == "10.0.0.2");

        // Aynı hedef tekrar: başa taşınır, çift kayıt olmaz, ad boşsa eski ad korunur.
        ConnectionHistory.Record(list, "10.0.0.5", "", "relay", t0.AddHours(1));
        Assert.Equal(ConnectionHistory.MaxItems, list.Count);
        Assert.Single(list, x => x.Target == "10.0.0.5");
        Assert.Equal(("10.0.0.5", "PC5", "relay"), (list[0].Target, list[0].Name, list[0].Via));

        Assert.True(ConnectionHistory.SetName(list, "10.0.0.5", "YENI"));
        Assert.Equal("YENI", list[0].Name);
        Assert.True(ConnectionHistory.Remove(list, "10.0.0.5"));
        Assert.False(ConnectionHistory.Remove(list, "10.0.0.5"));
    }
}
