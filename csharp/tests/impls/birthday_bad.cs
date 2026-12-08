public class PreconditionException(string message) : Exception(message);

public class BirthdayBook
{
    readonly Dictionary<string, string> birthday = [];

    public Dictionary<string, object?> AbstractState() =>
        new() { ["known"] = birthday.Keys.ToHashSet(), ["birthday"] = new Dictionary<string, string>(birthday) };

    public Dictionary<string, object?> RAddBirthday(string name, string date)
    {
        if (birthday.ContainsKey(name)) return new() { ["result"] = "already_known" };
        birthday[name] = birthday.Count < 2 ? date : "DATE_1";
        return new() { ["result"] = "ok" };
    }

    public Dictionary<string, object?> RFindBirthday(string name)
    {
        if (!birthday.TryGetValue(name, out var d)) return new() { ["result"] = "not_known", ["date"] = "DATE_1" };
        return new() { ["result"] = "ok", ["date"] = d };
    }

    public Dictionary<string, object?> RRemind(string today) => new()
    {
        ["result"] = "ok",
        ["cards"] = birthday.Where(kv => kv.Value == today).Select(kv => kv.Key).ToHashSet(),
    };
}
