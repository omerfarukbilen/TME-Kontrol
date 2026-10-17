namespace Tme.Core.Sessions;

/// <summary>Oturum kapanış nedenleri: tel kodu (bye.reason) ve kullanıcıya gösterilen Türkçe metin.</summary>
public static class CloseReasons
{
    /// <summary>bye.reason kodları (PROTOKOL: control "bye").</summary>
    public const string Kicked = "kicked";     // host kullanıcısı oturumu sonlandırdı
    public const string Shutdown = "shutdown"; // host uygulaması kapanıyor
    public const string User = "user";         // controller kullanıcısı bağlantıyı kesti

    /// <summary>
    /// Kapanış metni. <paramref name="byeReason"/> karşı taraftan bye geldiyse onun kodu ("" = nedensiz bye),
    /// gelmediyse null. <paramref name="error"/> Mux'un kapanış hatası (yerel kapatmada null).
    /// </summary>
    public static string Describe(string? byeReason, Exception? error) => byeReason switch
    {
        Kicked => "Karşı taraf oturumu sonlandırdı",
        Shutdown => "Karşı taraf uygulamayı kapattı",
        not null => "Karşı taraf oturumu kapattı",
        null => error switch
        {
            null => "Oturum kapatıldı",
            InvalidDataException => "Bağlantı bozuldu (geçersiz veri)",
            TimeoutException => "Bağlantı zaman aşımına uğradı",
            _ => "Bağlantı koptu", // EndOfStream, IOException, SocketException …
        },
    };
}
