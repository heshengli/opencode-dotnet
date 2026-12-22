namespace OpenCodeNet.Persistence;

/// <summary>
/// schema 字段类型的单一映射源。所有语言生成器共用，避免 C#/TS/Python 漂移。
/// </summary>
public static class SchemaTypeMap
{
    public const string String = "string";
    public const string Int = "int";
    public const string Long = "long";
    public const string Bool = "bool";
    public const string DateTime = "datetime";

    private static readonly HashSet<string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        String, Int, Long, Bool, DateTime,
    };

    public static bool IsKnown(string type) => Known.Contains(type);

    public static string Canonical(string type)
    {
        var value = (type ?? "").Trim().ToLowerInvariant();
        return IsKnown(value) ? value : String;
    }

    public static string ToCSharp(string type, bool required)
    {
        var baseType = Canonical(type) switch
        {
            Int => "int",
            Long => "long",
            Bool => "bool",
            DateTime => "DateTimeOffset",
            _ => "string",
        };
        return required ? baseType : baseType + "?";
    }

    public static string ToTypeScript(string type, bool required)
    {
        var baseType = Canonical(type) switch
        {
            Int or Long => "number",
            Bool => "boolean",
            _ => "string", // datetime 用 ISO string 表示
        };
        return required ? baseType : baseType + " | undefined";
    }

    public static string ToPython(string type, bool required)
    {
        var baseType = Canonical(type) switch
        {
            Int or Long => "int",
            Bool => "bool",
            _ => "str", // datetime 用 ISO string 表示
        };
        return required ? baseType : $"Optional[{baseType}]";
    }
}
