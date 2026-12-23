namespace Norn.Updates;

/// <summary>A release newer than the running Norn, and its installer.</summary>
/// <param name="Version">Three parts: 1.2.3.</param>
/// <param name="ReleasePage">The release on GitHub, with its notes.</param>
/// <param name="Size">The installer's size in bytes.</param>
/// <param name="Sha256">The installer's SHA-256 in hex, as GitHub reports it.</param>
public sealed record AvailableUpdate(Version Version, Uri ReleasePage, Uri Installer, long Size, string Sha256);
