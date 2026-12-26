using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using TicketWeave.Server.Data;

namespace TicketWeave.Server.Infrastructure;

/// <summary>
/// The one place that sets how passwords are hashed: ASP.NET Core Identity's PBKDF2 with HMAC-SHA512, a random 128-bit salt
/// and more rounds than its default of 100,000. Every hash must use this, also the dummy one for unknown usernames.
/// Otherwise response times would tell which usernames exist.
/// </summary>
public static class Passwords
{
    /// <summary>OWASP Password Storage Cheat Sheet for PBKDF2-HMAC-SHA512, read on 2026-12-23.</summary>
    public const int Iterations = 220_000;

    private static readonly PasswordHasher<AppUser> Hasher = new(Options.Create(new PasswordHasherOptions { IterationCount = Iterations }));
    private static readonly string Dummy = Hash(LabBootstrap.NewSecret());

    public static string Hash(string password) => Hasher.HashPassword(null!, password);

    /// <summary>Takes as long as checking a real password.</summary>
    public static void PretendToVerify(string password) => Hasher.VerifyHashedPassword(null!, Dummy, password);
}
