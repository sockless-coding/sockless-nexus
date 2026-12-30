using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Common.DeviceChange;

/// <summary>The preview for the power of a real computer, the same for everything that can switch it.</summary>
public static class MachinePowerPlan
{
    /// <exception cref="ChangeRefusedException">There is nothing to reset.</exception>
    public static ChangePlan Make(string now, MachinePower to)
    {
        if (to == MachinePower.Reset && now != "On")
            throw new ChangeRefusedException("It isn't on. Turn it on instead.");
        var plan = new ChangePlan([new("Power", now, to switch { MachinePower.On => "On", MachinePower.Off => "Off", _ => "Off and on" })], null, []);
        if (to != MachinePower.On)
            plan.Notes.Add("The power goes at once, as when somebody holds the button. Nothing is saved, and virtual machines on it are not shut down first. When its system still answers, shut it down there.");
        return plan;
    }
}
