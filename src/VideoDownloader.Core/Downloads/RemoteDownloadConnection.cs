using System.Text;

namespace VideoDownloader.Native;

internal sealed record RemoteDownloadConnection
{
    internal Uri Address { get; }
    internal string Username { get; }
    internal string Password { get; }

    internal RemoteDownloadConnection(Uri address,string username,string password)
    {
        Address=NormalizeAddress(address);
        if(string.IsNullOrWhiteSpace(username) || username.Contains(':') || username.Any(char.IsControl) ||
            string.IsNullOrEmpty(password) || password.Any(char.IsControl) ||
            Encoding.UTF8.GetByteCount(username)+Encoding.UTF8.GetByteCount(password)+1>3072)
            throw new ArgumentException(ErrorMessages.Text("Проверьте логин и пароль сервера.","Check the server username and password."));

        Username=username;
        Password=password;
    }

    internal static Uri ParseAddress(string address)
    {
        if(address.Any(char.IsControl) || !Uri.TryCreate(address.Trim(),UriKind.Absolute,out var parsed))throw InvalidAddress();
        return NormalizeAddress(parsed);
    }

    private static Uri NormalizeAddress(Uri address)
    {
        if(!address.IsAbsoluteUri || address.Host.Length==0 || address.UserInfo.Length!=0 || address.Query.Length!=0 ||
            address.Fragment.Length!=0 || address.AbsoluteUri.Length>2048 ||
            (address.Scheme!=Uri.UriSchemeHttps && (address.Scheme!=Uri.UriSchemeHttp || !address.IsLoopback)))
            throw InvalidAddress();
        return address.AbsoluteUri.EndsWith('/')?address:new Uri(address.AbsoluteUri+"/",UriKind.Absolute);
    }

    private static ArgumentException InvalidAddress()=>new(ErrorMessages.Text(
        "Укажите HTTPS-адрес сервера или локальный HTTP-адрес SSH-туннеля, без логина, параметров и фрагмента в URL.",
        "Enter the server's HTTPS address or a loopback HTTP address for the SSH tunnel. Keep credentials, query parameters and fragments out of the URL."));
    public override string ToString()=>nameof(RemoteDownloadConnection);
}

internal sealed record LocalVpsRecovery(RemoteDownloadConnection? Connection,string? JobId);
