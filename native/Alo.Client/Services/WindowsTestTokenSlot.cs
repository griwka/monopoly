using Windows.Security.Credentials;

namespace Alo.Client.Services;

internal sealed class WindowsVaultTokenSlot : ITokenSlot
{
    private const int NotFound = unchecked((int)0x80070490);
    private const string User = "session";
    private readonly PasswordVault vault = new();
    private readonly string resource;
    private WindowsVaultTokenSlot(string resource) => this.resource = resource;
    internal static WindowsVaultTokenSlot Production() => new("Alo.Native.Server");
    internal static WindowsVaultTokenSlot Test(Guid scope)
    {
        if (scope == Guid.Empty) throw new ArgumentException("Invalid test scope");
        return new("Alo.M04.Test." + scope.ToString("N"));
    }
    private PasswordCredential? Find()
    {
        try { return vault.Retrieve(resource, User); }
        catch (Exception error) when (error.HResult == NotFound) { return null; }
    }
    public string? Read()
    {
        var credential = Find();
        if (credential is null) return null;
        credential.RetrievePassword(); // not-found here is failure, not missing
        var token = credential.Password;
        if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("Invalid credential");
        return token;
    }
    public void Add(string token)
    {
        if (Read() != null) throw new InvalidOperationException("Сохранённый сеанс уже существует.");
        vault.Add(new PasswordCredential(resource, User, token));
    }
    public void Remove(string expected)
    {
        var credential = Find();
        if (credential is null) return;
        credential.RetrievePassword();
        if (!string.Equals(credential.Password, expected, StringComparison.Ordinal))
            throw new InvalidOperationException("Сохранённый сеанс изменился.");
        vault.Remove(credential);
    }
}
