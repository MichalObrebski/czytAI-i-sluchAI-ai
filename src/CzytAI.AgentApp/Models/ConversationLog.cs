using System.Text;

namespace CzytAI.AgentApp.Models;

/// <summary>
/// Text of the conversation and technical log lines shown in the companion window.
/// Lines may be added from any thread.
/// </summary>
public sealed class ConversationLog {
    private readonly Lock _lock = new();
    private readonly StringBuilder _text = new();

    /// <summary>Raised after a line is added, on the thread that added it.</summary>
    public event Action? Changed;

    public string Text {
        get {
            lock (_lock) {
                return _text.ToString();
            }
        }
    }

    /// <summary>Adds a line; with no argument, adds an empty line that separates entries.</summary>
    public void AppendLine(string line = "") {
        lock (_lock) {
            _text.Append(line).Append("\r\n");
        }

        Changed?.Invoke();
    }
}
