namespace Orchid.Desktop.Service;

/// <summary>
/// 로그인으로 발급받은 토큰과 화면에 표시할 사용자 정보입니다.
/// </summary>
/// <param name="AccessToken">릴레이 연결에 보내는 액세스 토큰</param>
/// <param name="RefreshToken">액세스 토큰을 갱신하는 리프레시 토큰. 발급되지 않았으면 null입니다.</param>
/// <param name="ExpiresAt">액세스 토큰 만료 시각</param>
/// <param name="UserName">사용자 표시 이름</param>
/// <param name="UserEmail">사용자 이메일 주소</param>
public sealed record OrchidTokenSession(
    string AccessToken,
    string? RefreshToken,
    DateTimeOffset ExpiresAt,
    string UserName,
    string UserEmail)
{
    /// <summary>
    /// 로그나 예외 메시지에 토큰이 남지 않도록 형식 이름만 반환합니다.
    /// </summary>
    /// <returns>형식 이름</returns>
    public override string ToString()
    {
        return nameof(OrchidTokenSession);
    }
}
