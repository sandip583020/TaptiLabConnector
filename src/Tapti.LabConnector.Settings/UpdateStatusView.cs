using System.Globalization;
using Tapti.LabConnector.Core.Storage;

namespace Tapti.LabConnector.Settings;

/// <summary>The Status tab's "Updates" line, from <c>update-status.json</c> (written by the updater task).</summary>
public static class UpdateStatusView
{
    public const string NeverCheckedText = "Not checked yet (the updater runs daily at 03:00 and 10 minutes after start-up)";

    /// <returns>The text, and whether it is a problem the lab admin should look at.</returns>
    public static (string Text, bool IsProblem) Describe(UpdateResult? result)
    {
        if (result is null)
        {
            return (NeverCheckedText, false);
        }

        var when = result.CheckedAt.ToString("dd-MM-yyyy hh:mm tt", CultureInfo.InvariantCulture);
        var label = result.Outcome switch
        {
            UpdateOutcome.Installed => "Updated",
            UpdateOutcome.UpToDate => "Up to date",
            UpdateOutcome.NoUpdateOffered => "No update offered",
            UpdateOutcome.NotPaired => "Not checked (not paired)",
            UpdateOutcome.Disabled => "Updates disabled",
            UpdateOutcome.Refused => "Update refused",
            UpdateOutcome.Failed => "Update check failed",
            _ => result.Outcome.ToString(),
        };
        return ($"{label} — {when}: {result.Message}", result.Outcome is UpdateOutcome.Refused or UpdateOutcome.Failed);
    }
}
