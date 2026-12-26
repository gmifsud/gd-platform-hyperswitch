using System.Security.Cryptography;

namespace Hyperswitch.Application;

/// <summary>Identifiers in the router's format: a prefix, an underscore and 20 random alphanumeric characters.</summary>
public static class Identifiers
{
    private const string Alphabet = "0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ";
    private const int Length = 20;

    public static string New(string prefix) => $"{prefix}_{RandomNumberGenerator.GetString(Alphabet, Length)}";
}
