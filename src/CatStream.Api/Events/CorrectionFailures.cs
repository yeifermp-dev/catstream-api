using System.Text.RegularExpressions;
using Npgsql;

namespace CatStream.Api;

public static class CorrectionFailures
{
    public const string Unreachable = "DB unreachable";
    public const string NotConfigured = "database is not configured";

    public static string Describe(Exception exception)
    {
        if (exception is PostgresException postgres)
        {
            var relation = Relation(postgres);
            if (postgres.SqlState == PostgresErrorCodes.InsufficientPrivilege)
            {
                return relation is null ? "permission denied" : "permission denied on " + relation;
            }

            if (postgres.SqlState is PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.UndefinedObject)
            {
                return relation is null ? "relation missing" : "relation missing " + relation;
            }

            if (IsUnreachable(postgres.SqlState))
            {
                return Unreachable;
            }

            return "database error";
        }

        return Unreachable;
    }

    private static bool IsUnreachable(string? sqlState)
    {
        return sqlState is "08000" or "08001" or "08003" or "08004" or "08006" or "57P01" or "57P02" or "57P03" or "53300";
    }

    private static string? Relation(PostgresException postgres)
    {
        if (SafeIdentifier(postgres.TableName) is { } table)
        {
            return table;
        }

        var text = postgres.MessageText ?? "";
        var permission = Regex.Match(
            text,
            @"^permission denied for (?:table|sequence) ([A-Za-z_][A-Za-z0-9_]*)$",
            RegexOptions.CultureInvariant);
        if (permission.Success)
        {
            return SafeIdentifier(permission.Groups[1].Value);
        }

        var missing = Regex.Match(
            text,
            @"^relation ""([A-Za-z_][A-Za-z0-9_]*)"" does not exist$",
            RegexOptions.CultureInvariant);
        if (missing.Success)
        {
            return SafeIdentifier(missing.Groups[1].Value);
        }

        return null;
    }

    private static string? SafeIdentifier(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 63)
        {
            return null;
        }

        if (!char.IsAsciiLetter(name[0]) && name[0] != '_')
        {
            return null;
        }

        foreach (var c in name)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '_')
            {
                return null;
            }
        }

        return name;
    }
}
