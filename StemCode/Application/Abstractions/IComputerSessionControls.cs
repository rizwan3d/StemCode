namespace StemCode.Application.Abstractions;

internal interface IComputerSessionControls
{
    string Status(string sessionId);
    void Reserve(string sessionId);
    void Release();
    IDisposable BeginAction(string? sessionId);
}

internal interface IComputerApplicationPolicy
{
    string Describe();
    void Set(string application, bool? allowed);
    void SetRestricted(bool enabled);
    void Authorize(string? application);
    void AuthorizeBackground(string application);
}
