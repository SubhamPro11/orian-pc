namespace OrionStore.Models;

public enum PlatformType
{
    PC,
    Android,
    TV,
    Unknown
}

public enum UpdateStream
{
    Stable,
    Beta,
    Alpha,
    Nightly
}

public enum PackageType
{
    Exe,
    Msi,
    Msix,
    Zip,
    Unknown
}

public enum SourceProvider
{
    GitHub,
    GitLab,
    Codeberg,
    WinGet,
    Direct,
    Unknown
}
