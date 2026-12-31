namespace Editor.Core.Extensibility;

/// <summary>登録の取り消し。何度 Dispose しても <paramref name="remove"/> は1回だけ走る。</summary>
internal sealed class RegistrationHandle(Action remove) : IDisposable
{
    private Action? _remove = remove;
    public void Dispose() => Interlocked.Exchange(ref _remove, null)?.Invoke();
}
