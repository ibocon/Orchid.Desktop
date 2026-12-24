namespace Orchid.Desktop.Service;

/// <summary>
/// 앱을 다시 시작해도 로그인을 이어 갈 수 있도록 토큰을 보관하는 저장소 계약입니다.
/// </summary>
/// <remarks>저장소를 쓸 수 없어도 예외를 던지지 않으며, 이때 로그인은 앱이 실행되는 동안만 유지됩니다.</remarks>
public interface IOrchidTokenStore
{
    /// <summary>
    /// 보관한 토큰을 읽습니다.
    /// </summary>
    /// <returns>보관한 토큰. 없거나 읽을 수 없으면 null입니다.</returns>
    Task<OrchidTokenSession?> LoadAsync();

    /// <summary>
    /// 토큰을 보관합니다. 이전 값은 덮어씁니다.
    /// </summary>
    /// <param name="session">보관할 토큰</param>
    /// <returns>비동기 작업</returns>
    Task SaveAsync(OrchidTokenSession session);

    /// <summary>
    /// 보관한 토큰을 지웁니다.
    /// </summary>
    void Clear();
}
