using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenWigiDash.SmartLifePlugin.Tuya;

/// <summary>Um data center da Tuya: onde fica o projeto da Tuya IoT Platform.</summary>
public sealed record TuyaDataCenter(string Id, string Name, string BaseUrl)
{
    /// <summary>
    /// Os data centers da Tuya Cloud API. A América Ocidental vem primeiro porque é a que atende contas do Brasil; a
    /// detecção automática tenta nesta ordem.
    /// </summary>
    public static IReadOnlyList<TuyaDataCenter> All { get; } =
    [
        new("us", "América Ocidental", "https://openapi.tuyaus.com"),
        new("ueaz", "América Oriental", "https://openapi-ueaz.tuyaus.com"),
        new("eu", "Europa Central", "https://openapi.tuyaeu.com"),
        new("weaz", "Europa Ocidental", "https://openapi-weaz.tuyaeu.com"),
        new("in", "Índia", "https://openapi.tuyain.com"),
        new("cn", "China", "https://openapi.tuyacn.com"),
    ];

    public static TuyaDataCenter? Find(string? id) => All.FirstOrDefault(d => d.Id == id);
}

/// <summary>
/// A chave do projeto na Tuya IoT Platform (Access ID e Access Secret) e o data center dele. <c>DataCenter</c>
/// <c>null</c> = descobrir sozinho na primeira conexão.
/// </summary>
public sealed record TuyaAccount(string AccessId, string Secret, string? DataCenter)
{
    public bool IsComplete => !string.IsNullOrWhiteSpace(AccessId) && !string.IsNullOrWhiteSpace(Secret);
}

/// <summary>
/// A conta do plugin, em <c>%LOCALAPPDATA%\OpenWigiDash\WidgetData\SmartLife\account.json</c>. O Secret vai
/// criptografado por DPAPI para o usuário do Windows, como a senha do plugin do OBS. Fica fora das configurações da
/// instância porque elas vão junto ao duplicar e não são lugar de chave.
/// </summary>
public sealed class TuyaAccountStore(string path, ISecretProtector protector)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly Lock _lock = new();

    public static TuyaAccountStore Default { get; } = new(System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenWigiDash", "WidgetData", "SmartLife", "account.json"),
        DpapiProtector.Instance);

    public string FilePath { get; } = path;

    /// <summary>A conta mudou na página do plugin.</summary>
    public event Action? Saved;

    /// <summary>A conta salva, ou <c>null</c> se ainda não configurou (ou o Secret é de outro usuário do Windows).</summary>
    public TuyaAccount? Load()
    {
        AccountFile? file;
        try
        {
            file = File.Exists(FilePath) ? JsonSerializer.Deserialize<AccountFile>(File.ReadAllText(FilePath)) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
        if (file is null || string.IsNullOrWhiteSpace(file.AccessId))
            return null;
        string secret;
        try
        {
            secret = string.IsNullOrEmpty(file.Secret) ? "" : protector.Unprotect(file.Secret);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or PlatformNotSupportedException)
        {
            secret = ""; // de outro usuário ou PC: pede de novo
        }
        return new TuyaAccount(file.AccessId.Trim(), secret, TuyaDataCenter.Find(file.DataCenter)?.Id);
    }

    public void Save(TuyaAccount account)
    {
        lock (_lock)
        {
            var file = new AccountFile
            {
                AccessId = account.AccessId.Trim(),
                Secret = string.IsNullOrEmpty(account.Secret) ? null : protector.Protect(account.Secret.Trim()),
                DataCenter = account.DataCenter,
            };
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(file, Json));
        }
        Saved?.Invoke();
    }

    public void Delete()
    {
        lock (_lock)
        {
            if (File.Exists(FilePath))
                File.Delete(FilePath);
        }
        Saved?.Invoke();
    }

    private sealed record AccountFile
    {
        [JsonPropertyName("accessId")] public string? AccessId { get; init; }
        [JsonPropertyName("secret")] public string? Secret { get; init; }
        [JsonPropertyName("dataCenter")] public string? DataCenter { get; init; }
    }
}

/// <summary>Guarda o Secret em disco sem deixá-lo legível.</summary>
public interface ISecretProtector
{
    string Protect(string secret);
    string Unprotect(string stored);
}

/// <summary>DPAPI do Windows, escopo do usuário.</summary>
internal sealed class DpapiProtector : ISecretProtector
{
    private static readonly byte[] Entropy = "OpenWigiDash.SmartLifePlugin"u8.ToArray();

    public static DpapiProtector Instance { get; } = new();

    public string Protect(string secret) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), Entropy, DataProtectionScope.CurrentUser));

    public string Unprotect(string stored) =>
        Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored), Entropy, DataProtectionScope.CurrentUser));
}
