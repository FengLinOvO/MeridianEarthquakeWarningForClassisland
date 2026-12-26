namespace Meridian.EarthquakeWarning.Services;

public partial class EewService
{
    private bool _simulationRunning;

    public async Task StartSimulationFromSettingsAsync()
    {
        if (_simulationRunning) return;

        _simulationRunning = true;

        try { await _engine.RunSimulationAsync().ConfigureAwait(false); }
        finally { _simulationRunning = false; }
    }

    public void StopSimulation() => _engine.StopSimulation();
}
