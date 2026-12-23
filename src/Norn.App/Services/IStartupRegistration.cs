namespace Norn.App.Services;

/// <summary>Starting Norn when the user signs in to Windows (<c>StartupRegistration</c>).</summary>
public interface IStartupRegistration
{
    bool IsEnabled { get; }

    /// <summary>Turns it on or off; false if Windows refused.</summary>
    bool TurnOn(bool enabled);
}
