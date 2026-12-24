using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Orchid.Desktop.Service;

/// <summary>
/// 토큰을 OS가 보호하는 MAUI <see cref="SecureStorage"/>에 보관합니다.
/// </summary>
/// <param name="logger">저장소 오류를 남기는 로거. 토큰 값은 남기지 않습니다.</param>
public sealed partial class SecureStorageTokenStore(ILogger<SecureStorageTokenStore> logger) : IOrchidTokenStore
{
    private const string StorageKey = "Orchid.TokenSession";

    /// <inheritdoc />
    public async Task<OrchidTokenSession?> LoadAsync()
    {
        try
        {
            string? json = await SecureStorage.Default.GetAsync(StorageKey).ConfigureAwait(false);
            return string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<OrchidTokenSession>(json);
        }
        catch (Exception exception)
        {
            // 플랫폼마다 예외 형식이 다르다. 읽을 수 없는 토큰은 없는 것으로 보고 다시 로그인하게 한다.
            LogStorageFailure(nameof(LoadAsync), exception.GetType().Name);
            return null;
        }
    }

    /// <inheritdoc />
    public async Task SaveAsync(OrchidTokenSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        try
        {
            await SecureStorage.Default.SetAsync(StorageKey, JsonSerializer.Serialize(session)).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogStorageFailure(nameof(SaveAsync), exception.GetType().Name);
        }
    }

    /// <inheritdoc />
    public void Clear()
    {
        try
        {
            SecureStorage.Default.Remove(StorageKey);
        }
        catch (Exception exception)
        {
            LogStorageFailure(nameof(Clear), exception.GetType().Name);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "토큰 저장소를 쓸 수 없습니다. 작업: {Operation}, 예외: {ExceptionType}")]
    private partial void LogStorageFailure(string operation, string exceptionType);
}
