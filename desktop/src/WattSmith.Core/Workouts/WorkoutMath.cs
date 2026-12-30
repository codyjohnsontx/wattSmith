namespace WattSmith.Core.Workouts;

public static class WorkoutMath
{
    public static int PercentToWatts(double ftp, double percent) => (int)JsMath.Round(ftp * percent / 100);
}
