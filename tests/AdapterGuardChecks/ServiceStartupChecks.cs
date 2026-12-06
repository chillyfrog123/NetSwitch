using System.ComponentModel;
using NetSwitch.Tray;

internal static class ServiceStartupChecks
{
    internal static void Run()
    {
        int direct = 0, elevated = 0;
        void Start() { direct++; }
        void Elevate() { elevated++; }
        void Denied() { direct++; throw new Win32Exception(5); }
        Check(ServiceStartup.Ensure(true, () => 4, Start, Elevate) is null && direct == 0 && elevated == 0,
            "a running service is left alone");
        Check(ServiceStartup.Ensure(true, () => 2, Start, Elevate) is null && direct == 0 && elevated == 0,
            "a starting service is left alone");
        Check(ServiceStartup.Ensure(true, () => 1, Start, Elevate) is null && direct == 1 && elevated == 0,
            "a stopped installed service is started once");
        Check(ServiceStartup.Ensure(false, () => 1, Denied, Elevate) is not null && direct == 2 && elevated == 0,
            "automatic sign-in never raises an elevation prompt");
        Check(ServiceStartup.Ensure(true, () => 1, Denied, Elevate) is null && elevated == 1,
            "an explicit launch may request Windows approval");
        Check(ServiceStartup.Ensure(true, () => throw new Win32Exception(1060), Start, Elevate)?.Contains("not installed") == true && elevated == 1,
            "no attempt is made to create a missing service");
        Check(ServiceStartup.Ensure(true, () => 1, Denied, () => throw new Win32Exception(1223))?.Contains("cancel") == true,
            "cancelling Windows approval is handled");
    }

    private static void Check(bool valid, string name)
    {
        if (!valid) throw new InvalidOperationException(name);
    }
}
