using System.Security.Cryptography;
using System.Text;

namespace Keystone.Core.Domain;

/// <summary>
/// Name-based GUIDs (RFC 9562 version 5). The seeder uses them for system items and templates, so every
/// environment seeded from scratch gets the same IDs and serialized content can be pushed between them.
/// </summary>
public static class StableId
{
    private static readonly Guid Namespace = new("5b1f7e2a-4c1d-4a8e-9b6f-2d0c8e7a1f34");

    public static Guid ForItemPath(string path) => Create("item:" + path.ToLowerInvariant());
    public static Guid ForTemplate(string name) => Create("template:" + name.ToLowerInvariant());

    public static Guid Create(string name)
    {
        Span<byte> ns = stackalloc byte[16];
        Namespace.TryWriteBytes(ns, bigEndian: true, out _);
        var input = new byte[16 + Encoding.UTF8.GetByteCount(name)];
        ns.CopyTo(input);
        Encoding.UTF8.GetBytes(name, input.AsSpan(16));
        var hash = SHA1.HashData(input);
        hash[6] = (byte)((hash[6] & 0x0F) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash.AsSpan(0, 16), bigEndian: true);
    }
}
