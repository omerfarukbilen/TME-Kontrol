namespace Tme.Core.Sessions;

/// <summary>Son bağlantılar kaydı (UI-API.md HistoryItem). Parola tutulmaz.</summary>
public sealed class HistoryItem
{
    public string Target { get; set; } = "";
    public string Name { get; set; } = "";
    public DateTimeOffset LastConnected { get; set; }
    public string Via { get; set; } = "direct";
}

/// <summary>Son bağlantılar listesi üzerinde işlemler; en yeni başta, hedef başına tek kayıt, en çok <see cref="MaxItems"/>.</summary>
public static class ConnectionHistory
{
    public const int MaxItems = 12;

    /// <summary>Başarılı bağlantıyı başa ekler. Ad boşsa önceki kayıttaki ad korunur.</summary>
    public static void Record(List<HistoryItem> list, string target, string? name, string via, DateTimeOffset when)
    {
        if (string.IsNullOrWhiteSpace(target)) return;
        target = target.Trim();
        var old = list.FirstOrDefault(x => Same(x.Target, target));
        list.RemoveAll(x => Same(x.Target, target));
        list.Insert(0, new HistoryItem
        {
            Target = target,
            Name = string.IsNullOrWhiteSpace(name) ? old?.Name ?? "" : name,
            LastConnected = when,
            Via = via,
        });
        if (list.Count > MaxItems) list.RemoveRange(MaxItems, list.Count - MaxItems);
    }

    /// <summary>Uzak ad sonradan (welcome) gelince kaydı günceller. Değiştiyse true.</summary>
    public static bool SetName(List<HistoryItem> list, string target, string name)
    {
        var item = list.FirstOrDefault(x => Same(x.Target, target.Trim()));
        if (item is null || string.IsNullOrWhiteSpace(name) || item.Name == name) return false;
        item.Name = name;
        return true;
    }

    public static bool Remove(List<HistoryItem> list, string target)
        => list.RemoveAll(x => Same(x.Target, target.Trim())) > 0;

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
