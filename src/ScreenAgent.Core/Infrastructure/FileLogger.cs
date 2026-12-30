using System.Text;

namespace ScreenAgent.Core.Infrastructure;

public interface IAppLogger
{
    void Log(string level, string message, Exception? exception = null);
    IReadOnlyList<string> Recent(int count = 200);
    event Action<string>? LineLogged;
}

/// <summary>Rotating daily log file, capped at 10 MB per day, plus an in-memory ring buffer for the UI.</summary>
public sealed class FileLogger : IAppLogger
{
    private const long MaxBytesPerDay = 10 * 1024 * 1024;
    private readonly string _directory;
    private readonly object _gate = new();
    private readonly LinkedList<string> _recent = new();
    private readonly int _recentLimit;

    public event Action<string>? LineLogged;

    public FileLogger(string directory, int recentLimit = 500)
    {
        _directory = directory;
        Directory.CreateDirectory(directory);
        _recentLimit = Math.Max(10, recentLimit);
    }

    public void Log(string level, string message, Exception? exception = null)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level.ToUpperInvariant()}] {message}";
        if (exception is not null) line += $" | {exception.GetType().Name}: {exception.Message}";
        lock (_gate)
        {
            _recent.AddLast(line);
            while (_recent.Count > _recentLimit) _recent.RemoveFirst();
            try
            {
                var path = Path.Combine(_directory, $"{DateTime.Now:yyyy-MM-dd}.log");
                var info = new FileInfo(path);
                if (info.Exists && info.Length >= MaxBytesPerDay)
                {
                    var archived = Path.Combine(_directory, $"{DateTime.Now:yyyy-MM-dd}.{DateTime.Now:HHmmss}.log");
                    File.Move(path, archived, overwrite: true);
                }
                File.AppendAllText(path, line + Environment.NewLine, Encoding.UTF8);
            }
            catch (IOException)
            {
                // Logging must never bring down automation.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
        try { LineLogged?.Invoke(line); } catch { }
    }

    public IReadOnlyList<string> Recent(int count = 200)
    {
        lock (_gate)
        {
            var skip = Math.Max(0, _recent.Count - count);
            return _recent.Skip(skip).ToList();
        }
    }
}
