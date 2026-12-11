namespace Amiasea.Aspire.Workflow.Contract;

public static class StringNamingExtensions
{
    public static string ToKebabCase(this string value)
    {
        if (string.IsNullOrEmpty(value)) return value;

        var chars = new List<char>(value.Length + 8);
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (char.IsUpper(c))
            {
                if (i > 0 && chars[^1] != '-') chars.Add('-');
                chars.Add(char.ToLowerInvariant(c));
            }
            else if (char.IsWhiteSpace(c) || c == '_')
            {
                if (chars.Count > 0 && chars[^1] != '-') chars.Add('-');
            }
            else
            {
                chars.Add(char.ToLowerInvariant(c));
            }
        }
        return new string(chars.ToArray());
    }
}
