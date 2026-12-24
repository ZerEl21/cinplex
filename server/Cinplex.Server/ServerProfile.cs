namespace Cinplex.Server;

// Inno Setup устанавливает сервер в фиксированную папку текущего пользователя.
// Копия программы, даже вместе с updates.json, не должна открывать рабочую базу.
internal sealed record ServerProfile(string DataDirectory, bool Development)
{
    internal static ServerProfile Resolve(string localAppData, string programDirectory)
    {
        if (!Path.IsPathFullyQualified(localAppData) || !Path.IsPathFullyQualified(programDirectory))
            throw new InvalidOperationException("Не удалось определить папки Cinplex.");
        var installed = Path.Combine(localAppData, "Programs", "Cinplex Server");
        var actual = Path.TrimEndingDirectorySeparator(Path.GetFullPath(programDirectory));
        var development = !actual.Equals(Path.GetFullPath(installed), StringComparison.OrdinalIgnoreCase);
        return new(Path.Combine(localAppData, development ? "Cinplex.Dev" : "Cinplex"), development);
    }

    internal ServerUpdates? Updates(Action exit) =>
        Development ? null : ServerUpdates.Installed(DataDirectory, exit);
}
