using System.Security.Cryptography;
using System.Text;

namespace DevTools.Providers;

/// <summary>
/// The reviewed-plan token: a short hash of everything a dry run showed. Apply rebuilds the plan
/// and refuses unless the token still matches, so the user only ever approves what they saw.
/// </summary>
public static class PlanToken
{
    public static string Compute(Action<BinaryWriter> write)
    {
        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
            write(writer);
        return Convert.ToHexString(SHA256.HashData(buffer.ToArray()))[..16];
    }
}
