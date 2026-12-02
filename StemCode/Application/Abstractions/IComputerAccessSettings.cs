namespace StemCode.Application.Abstractions;

internal interface IComputerAccessSettings
{
    ComputerAccessStatus GetStatus(string workspacePath);
    void SetGlobal(bool? enabled);
    void SetProject(string workspacePath, bool? enabled);
}

internal sealed record ComputerAccessStatus(bool? Global, bool? Project, bool EnvironmentEnabled, bool Valid = true)
{
    public bool Enabled => Valid && (Project ?? Global ?? EnvironmentEnabled);
    public string Source => !Valid ? "invalid settings" :
        Project.HasValue ? "project" : Global.HasValue ? "global" :
        EnvironmentEnabled ? "environment" : "default";
}
