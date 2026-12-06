using System.Reflection;
using Microsoft.Data.SqlClient;

namespace BuildingBlocks.Data.Tests;

/// <summary>
/// Builds a real <see cref="SqlException"/> carrying given error numbers. SqlClient has no public
/// constructor for it (only the driver creates one), so this goes through the same internal
/// factory the driver uses, by reflection, filling SqlError's internal constructor by parameter
/// name so a reordering in a later SqlClient fails loudly here rather than building a wrong error.
/// </summary>
internal static class SqlExceptions
{
    public static SqlException Create(params int[] numbers)
    {
        var errors = (SqlErrorCollection)Activator.CreateInstance(typeof(SqlErrorCollection), nonPublic: true)!;
        var add = typeof(SqlErrorCollection).GetMethod("Add", BindingFlags.Instance | BindingFlags.NonPublic, [typeof(SqlError)])
            ?? throw new InvalidOperationException("SqlErrorCollection.Add(SqlError) not found.");
        foreach (var number in numbers)
        {
            add.Invoke(errors, [Error(number)]);
        }

        var create = typeof(SqlException).GetMethod(
                "CreateException",
                BindingFlags.Static | BindingFlags.NonPublic,
                [typeof(SqlErrorCollection), typeof(string)])
            ?? throw new InvalidOperationException("SqlException.CreateException(SqlErrorCollection, string) not found.");
        return (SqlException)create.Invoke(null, [errors, "16.0.0"])!;
    }

    private static SqlError Error(int number)
    {
        var constructor = typeof(SqlError)
            .GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
            .OrderBy(c => c.GetParameters().Length)
            .First();
        var arguments = constructor.GetParameters().Select(p => p.Name switch
        {
            "infoNumber" => (object?)number,
            "errorState" => (byte)1,
            "errorClass" => (byte)16,
            "server" => "test",
            "errorMessage" => $"Test error {number}.",
            "procedure" => string.Empty,
            "lineNumber" => 1,
            "win32ErrorCode" => 0,
            "exception" => null,
            "batchIndex" => -1,
            _ => throw new InvalidOperationException($"Unexpected SqlError constructor parameter '{p.Name}'."),
        }).ToArray();
        return (SqlError)constructor.Invoke(arguments);
    }
}
