using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Power;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Mcd.Interop.Machine;

/// <summary>
/// Tells when a power plan is put in force.
/// </summary>
/// <remarks>
/// <para>
/// By Windows' own power-setting notification, so that nothing has to ask
/// which plan is in force every few seconds: a laptop's own utility switches
/// plans with its fan modes, at any moment and without a word to anybody.
/// </para>
/// <para>
/// Windows calls once at registration, and may call when the same plan is put
/// in force again. It is a nudge to look, not news of a change.
/// </para>
/// </remarks>
public static unsafe class PlanWatch
{
    /// <summary>GUID_ACTIVE_POWERSCHEME of winnt.h, which the metadata leaves out.</summary>
    private static readonly Guid ActivePlan = new("31f9f286-5084-42fe-b720-2b0264993763");

    private static readonly Lock Gate = new();
    private static Action? _switched;
    private static HPOWERNOTIFY _registration;

    /// <summary>Raised on a thread of Windows' own.</summary>
    public static event Action? Switched
    {
        add
        {
            lock (Gate)
            {
                _switched += value;

                if (_registration.IsNull)
                {
                    Register();
                }
            }
        }

        remove
        {
            lock (Gate)
            {
                _switched -= value;

                if (_switched is null && !_registration.IsNull)
                {
                    PInvoke.PowerSettingUnregisterNotification(_registration);
                    _registration = default;
                }
            }
        }
    }

    private static void Register()
    {
        // Never freed: nothing says whether Windows copies it or goes on
        // reading it, and it is sixteen bytes once.
        var how = (DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS*)RuntimeHelpers.AllocateTypeAssociatedMemory(
            typeof(PlanWatch), sizeof(DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS));
        how->Callback = &Told;

        Guid setting = ActivePlan;
        void* registration;

        if (PInvoke.PowerSettingRegisterNotification(
            &setting, REGISTER_NOTIFICATION_FLAGS.DEVICE_NOTIFY_CALLBACK, new HANDLE(how), &registration)
                == WIN32_ERROR.ERROR_SUCCESS)
        {
            _registration = (HPOWERNOTIFY)(nint)registration;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint Told(void* context, uint type, void* setting)
    {
        _switched?.Invoke();
        return 0;
    }
}
