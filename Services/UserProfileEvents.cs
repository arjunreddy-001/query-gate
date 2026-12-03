namespace DbAccessManager.Services;

/// <summary>Singleton bridge so a static profile save can refresh live interactive layouts.</summary>
public sealed class UserProfileEvents
{
    public event Action<string, string, string>? Changed;

    public void Publish(string userId, string displayName, string avatarPreset) =>
        Changed?.Invoke(userId, displayName, avatarPreset);
}
