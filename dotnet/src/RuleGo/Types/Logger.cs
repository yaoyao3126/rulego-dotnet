namespace RuleGo.Types;

public enum LogLevel { Debug = -1, Info, Warn, Error }

public interface ILogger
{
    void Log(LogLevel level, string message);
}

public static class LoggerExtensions
{
    extension(ILogger logger)
    {
        public void Debug(string m) => logger.Log(LogLevel.Debug, m);
        public void Info(string m) => logger.Log(LogLevel.Info, m);
        public void Warn(string m) => logger.Log(LogLevel.Warn, m);
        public void Error(string m) => logger.Log(LogLevel.Error, m);
    }
}

public sealed class StdLogger(TextWriter? writer = null) : ILogger
{
    private readonly Lock _lock = new();
    private TextWriter _writer = writer ?? Console.Out;
    public static StdLogger Default { get; } = new();
    public LogLevel Level { get; set { lock (_lock) field = value; } } = LogLevel.Info;
    public void SetOutput(TextWriter w) { lock (_lock) _writer = w; }

    public void Log(LogLevel level, string message)
    {
        lock (_lock)
        {
            if (level < Level) return;
            _writer.WriteLine($"[{level.ToString().ToUpperInvariant()}] {message}");
        }
    }
}
