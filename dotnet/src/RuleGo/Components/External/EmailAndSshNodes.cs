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
        try
        {
            var env = _hasVar ? NodeUtils.GetEnvAndMetadata(ctx, msg) : null;
            var mail = new MimeMessage { Subject = _subject.ExecuteAsString(env), Body = new TextPart("html") { Text = _body.ExecuteAsString(env) } };
            mail.From.Add(MailboxAddress.Parse(_from.ExecuteAsString(env)));
            void Add(InternetAddressList list, Template t) { foreach (var a in t.ExecuteAsString(env).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)) list.Add(MailboxAddress.Parse(a)); }
            Add(mail.To, _to);
            Add(mail.Cc, _cc);
            Add(mail.Bcc, _bcc);
            using var client = new SmtpClient { Timeout = Config.ConnectTimeout * 1000 };
            client.ServerCertificateValidationCallback = Tls.ServerCertificateCheck(Config.InsecureSkipVerify);
            await client.ConnectAsync(Config.SmtpHost, Config.SmtpPort > 0 ? Config.SmtpPort : 25, Config.EnableTls ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTlsWhenAvailable, ctx.Context.Token).ConfigureAwait(false);
            if (Config.Username.Length > 0 && client.Capabilities.Contains(SmtpCapability.Authentication))
            {
                // Same rule as Go's PlainAuth: no credentials over an unencrypted link, except to this machine.
                if (!client.IsSecure && Config.SmtpHost is not ("localhost" or "127.0.0.1" or "::1")) throw new RuleGoException("unencrypted connection");
                await client.AuthenticateAsync(Config.Username, Config.Password, ctx.Context.Token).ConfigureAwait(false);
            }
            await client.SendAsync(new MailKit.SendRequest(mail), ctx.Context.Token).ConfigureAwait(false);
            await client.DisconnectAsync(true, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e) { await ctx.TellFailure(msg, e as RuleGoException ?? new RuleGoException(e.Message, e)); return; }
        await ctx.TellSuccess(msg);
    }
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
    public StatusInfo ConnectionStatus() => _shared.ConnectionStatus();

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        if (Config.Host.Length == 0 || Config.Port == 0 || Config.Username.Length == 0 || (Config.Password.Length == 0 && Config.CertKeyFile.Length == 0)) throw ConfigEmpty;
        if (Config.Password.Length > 0 && Config.CertKeyFile.Length > 0) throw PasswordKeyExclusive;
        if (Config.Cmd.Length == 0) throw CmdEmpty;
        if (Config.CertKeyFile.Length > 0) _key = LoadKey(Config.CertKeyFile, Config.Password);
        _cmd = Template.Create(Config.Cmd);
        _shared.Init(ruleConfig, Type, $"{Config.Host}:{Config.Port}", ruleConfig.NodeClientInitNow, Connect, c => c.Dispose());
        _shared.BindChain(configuration);
    }

    /// <summary>
    /// Parses PEM content or a key file path (auto-detected). The password is used as the passphrase
    /// only when the key is encrypted, as in Go's parseSigner.
    /// </summary>
    internal static PrivateKeyFile LoadKey(string certKeyFile, string password)
    {
        byte[] pem;
        try { pem = certKeyFile.TrimStart().StartsWith("-----BEGIN", StringComparison.Ordinal) ? Encoding.UTF8.GetBytes(certKeyFile) : File.ReadAllBytes(certKeyFile); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new RuleGoException($"ssh: read private key file {certKeyFile}: {e.Message}", e); }
        try { return new(new MemoryStream(pem)); }
        catch (SshPassPhraseNullOrEmptyException) when (password.Length == 0) { throw new RuleGoException("ssh: private key is encrypted, please configure password (used as passphrase)"); }
        catch (SshPassPhraseNullOrEmptyException)
        {
            try { return new(new MemoryStream(pem), password); }
            catch (Exception e) when (e is SshException or ArgumentException or FormatException or NotSupportedException or System.Security.Cryptography.CryptographicException) { throw new RuleGoException($"ssh: parse encrypted private key: {e.Message}", e); }
        }
        catch (Exception e) when (e is SshException or ArgumentException or FormatException or NotSupportedException or System.Security.Cryptography.CryptographicException) { throw new RuleGoException($"ssh: parse private key: {e.Message}", e); }
    }

    private SshClient Connect()
    {
        AuthenticationMethod auth = _key is not null ? new PrivateKeyAuthenticationMethod(Config.Username, _key) : new PasswordAuthenticationMethod(Config.Username, Config.Password);
        var client = new SshClient(new ConnectionInfo(Config.Host, Config.Port, Config.Username, auth) { Timeout = TimeSpan.FromSeconds(30) });
        try { client.Connect(); return client; }
        catch (Exception e) when (e is SshException or System.Net.Sockets.SocketException) { client.Dispose(); throw new RuleGoException(e.Message, e); }
    }

    public override async ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg)
    {
        try
        {
            var client = _shared.Get();
            if (!client.IsConnected) { _shared.Close(); client = _shared.Get(); }
            using var cmd = client.CreateCommand(_cmd.ExecuteAsString(_cmd.HasVar ? NodeUtils.GetEnvAndMetadata(ctx, msg) : null));
            await cmd.ExecuteAsync(ctx.Context.Token).ConfigureAwait(false);
            msg.SetData(cmd.Result + cmd.Error);
            msg.DataType = DataTypes.Text;
            if (cmd.ExitStatus is not (0 or null)) { await ctx.TellFailure(msg, new RuleGoException($"Process exited with status {cmd.ExitStatus}")); return; }
        }
        catch (Exception e) when (e is SshException or RuleGoException or OperationCanceledException or ObjectDisposedException or System.Net.Sockets.SocketException)
        {
            if (e is SshConnectionException) { _shared.Close(); _shared.SetStatus(NodeStatus.Reconnecting, e.Message); }
            await ctx.TellFailure(msg, e as RuleGoException ?? new RuleGoException(e.Message, e));
            return;
        }
        await ctx.TellSuccess(msg);
    }

    public override void Destroy() => _shared.Close();
}
