namespace DeezSpoTag.Services.Download.Apple;

public interface IAppleAccountStatusProvider
{
    AppleAccountStatusSnapshot GetStatus();
}

public sealed record AppleAccountStatusSnapshot(
    string Status,
    string Message,
    bool NeedsTwoFactor,
    bool SessionReady)
{
    public static AppleAccountStatusSnapshot Missing =>
        new("missing", "Apple Music is not signed in.", false, false);
}

public sealed class NullAppleAccountStatusProvider : IAppleAccountStatusProvider
{
    public AppleAccountStatusSnapshot GetStatus()
    {
        return AppleAccountStatusSnapshot.Missing;
    }
}
