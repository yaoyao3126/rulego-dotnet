using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using Renci.SshNet;
using Renci.SshNet.Common;
namespace RuleGo.Components.External;

public sealed class Email
{
    [Field("From", "Sender email address", Required = true)] public string From { get; set; } = "";
    [Field("To", "Recipient email addresses, comma-separated for multiple", Required = true)] public string To { get; set; } = "";
    [JsonName("cc"), Field("CC", "CC email addresses, comma-separated for multiple")] public string Cc { get; set; } = "";
    [JsonName("bcc"), Field("BCC", "BCC email addresses, comma-separated for multiple")] public string Bcc { get; set; } = "";
    [Field("Subject", "Email subject, supports ${metadata.key} and ${msg.key} substitution", Required = true)] public string Subject { get; set; } = "";
    [Field("Body", "Email body content, supports ${metadata.key} and ${msg.key} substitution", Required = true)] public string Body { get; set; } = "";
}

public sealed class SendEmailConfiguration
{
    [Field("SMTP Host", "SMTP server address", Required = true)] public string SmtpHost { get; set; } = "";
    [Field("SMTP Port", "SMTP server port, default 25")] public int SmtpPort { get; set; }
    [Field("Username", "SMTP authentication username")] public string Username { get; set; } = "";
    [Field("Password", "SMTP authentication password")] public string Password { get; set; } = "";
    [Field("Enable TLS", "Enable TLS encryption")] public bool EnableTls { get; set; }
    [Field("Skip TLS Verify", "Set to true to skip TLS certificate verification")] public bool InsecureSkipVerify { get; set; }
    [Field("Email", "Email content configuration")] public Email Email { get; set; } = new();
    [Field("Connect Timeout (s)", "SMTP connection timeout in seconds")] public int ConnectTimeout { get; set; }
}

public sealed class SendEmailNode : NodeBase, IDesc
{
    private Template _from = null!, _to = null!, _cc = null!, _bcc = null!, _subject = null!, _body = null!;
    private bool _hasVar;
    public SendEmailConfiguration Config { get; } = new() { ConnectTimeout = 10 };
    public override string Type => "sendEmail";
    public override INode New() => new SendEmailNode();
    public string Desc => "Send email via SMTP with TLS support. Subject and body support ${metadata.key} and ${msg.key} substitution. Multiple recipients via comma separation. Routes to Success/Failure";

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        var e = Config.Email;
        if (e.To.Length == 0) throw new RuleGoException("to address can not empty");
        (_from, _to, _cc, _bcc, _subject, _body) = (Template.Create(e.From), Template.Create(e.To), Template.Create(e.Cc), Template.Create(e.Bcc), Template.Create(e.Subject), Template.Create(e.Body));
        _hasVar = new[] { _from, _to, _cc, _bcc, _subject, _body }.Any(t => t.HasVar);
        if (Config.ConnectTimeout <= 0) Config.ConnectTimeout = 10;
    }

    public override async ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg)
    {
        try { await DeliverAsync(Compose(_hasVar ? NodeUtils.GetEnvAndMetadata(ctx, msg) : null), ctx.Context.Token).ConfigureAwait(false); }
        catch (Exception e) { await ctx.TellFailure(msg, Errors.From(e)); return; }
        await ctx.TellSuccess(msg);
    }

    /// <summary>An HTML mail from the templates; To, Cc and Bcc are comma-separated lists.</summary>
    private MimeMessage Compose(IReadOnlyDictionary<string, object?>? env)
    {
        var mail = new MimeMessage { Subject = _subject.ExecuteAsString(env), Body = new TextPart("html") { Text = _body.ExecuteAsString(env) } };
        mail.From.Add(MailboxAddress.Parse(_from.ExecuteAsString(env)));
        AddAll(mail.To, _to.ExecuteAsString(env));
        AddAll(mail.Cc, _cc.ExecuteAsString(env));
        AddAll(mail.Bcc, _bcc.ExecuteAsString(env));
        return mail;
    }

    private static void AddAll(InternetAddressList list, string addresses)
    {
        foreach (var a in addresses.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)) list.Add(MailboxAddress.Parse(a));
    }

    /// <summary>Implicit TLS when enabled, else STARTTLS when offered; port 25 by default.</summary>
    private async Task DeliverAsync(MimeMessage mail, CancellationToken ct)
    {
        using var client = new SmtpClient { Timeout = Config.ConnectTimeout * 1000 };
        client.ServerCertificateValidationCallback = Tls.ServerCertificateCheck(Config.InsecureSkipVerify);
        var security = Config.EnableTls ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTlsWhenAvailable;
        await client.ConnectAsync(Config.SmtpHost, Config.SmtpPort > 0 ? Config.SmtpPort : 25, security, ct).ConfigureAwait(false);
        await AuthenticateAsync(client, ct).ConfigureAwait(false);
        await client.SendAsync(new MailKit.SendRequest(mail), ct).ConfigureAwait(false);
        await client.DisconnectAsync(true, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Logs in when a username is set and the server offers it. Same rule as Go's PlainAuth: no credentials over an
    /// unencrypted link, except to this machine.
    /// </summary>
    private async Task AuthenticateAsync(SmtpClient client, CancellationToken ct)
    {
        if (Config.Username.Length == 0 || !client.Capabilities.Contains(SmtpCapability.Authentication)) return;
        if (!client.IsSecure && !IsLocalHost(Config.SmtpHost)) throw new RuleGoException("unencrypted connection");
        await client.AuthenticateAsync(Config.Username, Config.Password, ct).ConfigureAwait(false);
    }

    private static bool IsLocalHost(string host) => host is "localhost" or "127.0.0.1" or "::1";
}

public sealed class SshConfiguration
{
    [Field("Host", "SSH server host address", Required = true, Ref = "primary")] public string Host { get; set; } = "";
    [Field("Port", "SSH server port, default 22", Required = true, Ref = "shared")] public int Port { get; set; }
    [Field("Username", "SSH login username", Required = true, Ref = "shared")] public string Username { get; set; } = "";
    [Field("Password", "SSH login password; when certKeyFile is set, used as the passphrase of the encrypted private key", Ref = "shared")] public string Password { get; set; } = "";
    [Field("Cert Key File", "SSH private key PEM content or file path, auto-detected; mutually exclusive with password", Ref = "shared")] public string CertKeyFile { get; set; } = "";
    [Field("Command", "Shell command to execute. Supports ${metadata.key} and ${msg.key} substitution", Required = true)] public string Cmd { get; set; } = "";
}

public sealed class SshNode : NodeBase, ISharedNode, IDesc, IConnectionStatus
{
    public static readonly RuleGoException ConfigEmpty = new("ssh config can not empty");
    public static readonly RuleGoException CmdEmpty = new("cmd can not empty");
    public static readonly RuleGoException PasswordKeyExclusive = new("ssh password and certKeyFile are mutually exclusive");

    private readonly SharedNode<SshClient> _shared = new();
    private Template _cmd = null!;
    private PrivateKeyFile? _key;
    public SshConfiguration Config { get; } = new() { Host = "127.0.0.1", Port = 22, Username = "root", Password = "password" };
    public override string Type => "ssh";
    public override INode New() => new SshNode();
    public string Desc => "SSH remote command execution. Connects to remote host and executes shell commands. cmd supports ${metadata.key} and ${msg.key} substitution. Routes to Success/Failure";
    public object? GetInstance() => _shared.Get();
    public async ValueTask<object?> GetInstanceAsync() => await _shared.GetAsync().ConfigureAwait(false);
    public StatusInfo ConnectionStatus() => _shared.ConnectionStatus();

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        Validate(Config);
        if (Config.CertKeyFile.Length > 0) _key = LoadKey(Config.CertKeyFile, Config.Password);
        _cmd = Template.Create(Config.Cmd);
        _shared.Init(ruleConfig, Type, $"{Config.Host}:{Config.Port}", ruleConfig.NodeClientInitNow, Connect, c => c.Dispose());
        _shared.BindChain(configuration);
    }

    /// <summary>Host, port, user and one secret are required; password and key file exclude each other; a command is required.</summary>
    private static void Validate(SshConfiguration c)
    {
        var hasPassword = c.Password.Length > 0;
        var hasKey = c.CertKeyFile.Length > 0;
        if (c.Host.Length == 0 || c.Port == 0 || c.Username.Length == 0 || !(hasPassword || hasKey)) throw ConfigEmpty;
        if (hasPassword && hasKey) throw PasswordKeyExclusive;
        if (c.Cmd.Length == 0) throw CmdEmpty;
    }

    /// <summary>
    /// Parses PEM content or a key file path (auto-detected). The password is used as the passphrase
    /// only when the key is encrypted, as in Go's parseSigner.
    /// </summary>
    internal static PrivateKeyFile LoadKey(string certKeyFile, string password) => ParseKey(ReadPem(certKeyFile), password);

    private static byte[] ReadPem(string certKeyFile)
    {
        if (certKeyFile.TrimStart().StartsWith("-----BEGIN", StringComparison.Ordinal)) return Encoding.UTF8.GetBytes(certKeyFile);
        try { return File.ReadAllBytes(certKeyFile); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new RuleGoException($"ssh: read private key file {certKeyFile}: {e.Message}", e); }
    }

    private static PrivateKeyFile ParseKey(byte[] pem, string password)
    {
        try { return new(new MemoryStream(pem)); }
        catch (SshPassPhraseNullOrEmptyException) when (password.Length == 0) { throw new RuleGoException("ssh: private key is encrypted, please configure password (used as passphrase)"); }
        catch (SshPassPhraseNullOrEmptyException) { return ParseEncryptedKey(pem, password); }
        catch (Exception e) when (IsKeyFormatError(e)) { throw new RuleGoException($"ssh: parse private key: {e.Message}", e); }
    }

    private static PrivateKeyFile ParseEncryptedKey(byte[] pem, string password)
    {
        try { return new(new MemoryStream(pem), password); }
        catch (Exception e) when (IsKeyFormatError(e)) { throw new RuleGoException($"ssh: parse encrypted private key: {e.Message}", e); }
    }

    /// <summary>The ways SSH.NET reports a key it cannot read, including a wrong passphrase.</summary>
    private static bool IsKeyFormatError(Exception e) =>
        e is SshException or ArgumentException or FormatException or NotSupportedException or System.Security.Cryptography.CryptographicException;

    private SshClient Connect()
    {
        AuthenticationMethod auth = _key is not null ? new PrivateKeyAuthenticationMethod(Config.Username, _key) : new PasswordAuthenticationMethod(Config.Username, Config.Password);
        var client = new SshClient(new ConnectionInfo(Config.Host, Config.Port, Config.Username, auth) { Timeout = TimeSpan.FromSeconds(30) });
        try { client.Connect(); return client; }
        catch (Exception e) when (e is SshException or System.Net.Sockets.SocketException) { client.Dispose(); throw new RuleGoException(e.Message, e); }
    }

    public override async ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg)
    {
        RuleGoException? error;
        try { error = await RunAsync(ctx, msg).ConfigureAwait(false); }
        catch (Exception e) when (IsSshFailure(e)) { error = Errors.From(e); }
        if (error is null) await ctx.TellSuccess(msg);
        else await ctx.TellFailure(msg, error);
    }

    private async Task<RuleGoException?> RunAsync(IRuleContext ctx, RuleMsg msg)
    {
        var client = await ConnectedClientAsync().ConfigureAwait(false);
        try { return await RunAsync(client, ctx, msg).ConfigureAwait(false); }
        catch (SshConnectionException e) { Drop(client, e); throw; }
    }

    /// <summary>Runs the command; its stdout then stderr become the message text. Null when it exits 0.</summary>
    private async Task<RuleGoException?> RunAsync(SshClient client, IRuleContext ctx, RuleMsg msg)
    {
        using var cmd = client.CreateCommand(_cmd.ExecuteAsString(_cmd.HasVar ? NodeUtils.GetEnvAndMetadata(ctx, msg) : null));
        await cmd.ExecuteAsync(ctx.Context.Token).ConfigureAwait(false);
        msg.SetData(cmd.Result + cmd.Error);
        msg.DataType = DataTypes.Text;
        return cmd.ExitStatus is 0 or null ? null : new RuleGoException($"Process exited with status {cmd.ExitStatus}");
    }

    /// <summary>The shared client, reconnected first when the server has dropped it.</summary>
    private async Task<SshClient> ConnectedClientAsync()
    {
        var client = await _shared.GetAsync().ConfigureAwait(false);
        if (client.IsConnected) return client;
        _shared.Discard(client);
        return await _shared.GetAsync().ConfigureAwait(false);
    }

    private static bool IsSshFailure(Exception e) =>
        e is SshException or RuleGoException or OperationCanceledException or ObjectDisposedException or System.Net.Sockets.SocketException;

    /// <summary>A lost connection is dropped so the next message redials.</summary>
    private void Drop(SshClient client, SshConnectionException e)
    {
        if (_shared.Discard(client)) _shared.SetStatus(NodeStatus.Reconnecting, e.Message);
    }

    public override void Destroy() => _shared.Close();
}
