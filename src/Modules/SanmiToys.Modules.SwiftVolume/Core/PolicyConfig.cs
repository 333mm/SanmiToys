using System;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace SanmiToys.Modules.SwiftVolume.Core;

public static class PolicyConfig
{
    private const string DevInterfaceAudioRender = "{e6327cad-dcec-4949-ae8a-991e976a79d2}";

    [ComImport]
    [Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
    internal class _PolicyConfigClient
    {
    }

    [Guid("F8679F50-850A-41CF-9C72-430F290290C8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat(string pszDeviceName, IntPtr ppFormat);
        [PreserveSig] int GetDeviceFormat(string pszDeviceName, bool bDefault, IntPtr ppFormat);
        [PreserveSig] int ResetDeviceFormat(string pszDeviceName);
        [PreserveSig] int SetDeviceFormat(string pszDeviceName, IntPtr pEndpointFormat, IntPtr mixFormat);
        [PreserveSig] int GetProcessingPeriod(string pszDeviceName, bool bDefault, IntPtr pmftDefaultPeriod, IntPtr pmftMinimumPeriod);
        [PreserveSig] int SetProcessingPeriod(string pszDeviceName, IntPtr pmftPeriod);
        [PreserveSig] int GetShareMode(string pszDeviceName, IntPtr pMode);
        [PreserveSig] int SetShareMode(string pszDeviceName, IntPtr pMode);
        [PreserveSig] int GetPropertyValue(string pszDeviceName, bool bFxStore, IntPtr key, IntPtr pv);
        [PreserveSig] int SetPropertyValue(string pszDeviceName, bool bFxStore, IntPtr key, IntPtr pv);
        [PreserveSig] int SetDefaultEndpoint(string pszDeviceName, ERole eRole);
        [PreserveSig] int SetEndpointVisibility(string pszDeviceName, bool bVisible);
    }

    internal enum EDataFlow
    {
        eRender = 0,
        eCapture = 1,
        eAll = 2
    }

    internal enum ERole
    {
        eConsole = 0,
        eMultimedia = 1,
        eCommunications = 2
    }

    // Windows 10 21H2+ / Windows 11
    [Guid("ab3d4648-e242-459f-b02f-541c70306324")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioPolicyConfigFactoryVariantFor21H2
    {
        // IInspectable
        [PreserveSig] int GetIids(out int iidCount, out IntPtr iids);
        [PreserveSig] int GetRuntimeClassName(out IntPtr className);
        [PreserveSig] int GetTrustLevel(out int trustLevel);

        [PreserveSig] int __slot0();
        [PreserveSig] int __slot1();
        [PreserveSig] int __slot2();
        [PreserveSig] int __slot3();
        [PreserveSig] int __slot4();
        [PreserveSig] int __slot5();
        [PreserveSig] int __slot6();
        [PreserveSig] int __slot7();
        [PreserveSig] int __slot8();
        [PreserveSig] int __slot9();
        [PreserveSig] int __slot10();
        [PreserveSig] int __slot11();
        [PreserveSig] int __slot12();
        [PreserveSig] int __slot13();
        [PreserveSig] int __slot14();
        [PreserveSig] int __slot15();
        [PreserveSig] int __slot16();
        [PreserveSig] int __slot17();
        [PreserveSig] int __slot18();

        [PreserveSig] int SetPersistedDefaultAudioEndpoint(uint processId, EDataFlow flow, ERole role, IntPtr deviceId);
        [PreserveSig] int GetPersistedDefaultAudioEndpoint(uint processId, EDataFlow flow, ERole role, out IntPtr deviceId);
        [PreserveSig] int ClearAllPersistedApplicationDefaultEndpoints();
    }

    // Windows 10 1803 - 21H1
    [Guid("2a59116d-6c4f-45e0-a74f-707e3fef9258")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioPolicyConfigFactoryVariantForDownlevel
    {
        // IInspectable
        [PreserveSig] int GetIids(out int iidCount, out IntPtr iids);
        [PreserveSig] int GetRuntimeClassName(out IntPtr className);
        [PreserveSig] int GetTrustLevel(out int trustLevel);

        [PreserveSig] int __slot0();
        [PreserveSig] int __slot1();
        [PreserveSig] int __slot2();
        [PreserveSig] int __slot3();
        [PreserveSig] int __slot4();
        [PreserveSig] int __slot5();
        [PreserveSig] int __slot6();
        [PreserveSig] int __slot7();
        [PreserveSig] int __slot8();
        [PreserveSig] int __slot9();
        [PreserveSig] int __slot10();
        [PreserveSig] int __slot11();
        [PreserveSig] int __slot12();
        [PreserveSig] int __slot13();
        [PreserveSig] int __slot14();
        [PreserveSig] int __slot15();
        [PreserveSig] int __slot16();
        [PreserveSig] int __slot17();
        [PreserveSig] int __slot18();

        [PreserveSig] int SetPersistedDefaultAudioEndpoint(uint processId, EDataFlow flow, ERole role, IntPtr deviceId);
        [PreserveSig] int GetPersistedDefaultAudioEndpoint(uint processId, EDataFlow flow, ERole role, out IntPtr deviceId);
        [PreserveSig] int ClearAllPersistedApplicationDefaultEndpoints();
    }

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    [DllImport("combase.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int WindowsCreateString(string? sourceString, int length, out IntPtr hstring);

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out uint length);

    private static readonly Regex EndpointIdRegex = new(@"(\{0\.0\.0\.0+\}\.\{[0-9a-fA-F\-]+\})", RegexOptions.Compiled);

    public static void SetDefaultDevice(string deviceId)
    {
        if (string.IsNullOrEmpty(deviceId)) return;
        try
        {
            var client = new _PolicyConfigClient() as IPolicyConfig;
            if (client != null)
            {
                client.SetDefaultEndpoint(deviceId, ERole.eConsole);
                client.SetDefaultEndpoint(deviceId, ERole.eMultimedia);
                client.SetDefaultEndpoint(deviceId, ERole.eCommunications);
            }
        }
        catch { }
    }

    /// <summary>
    /// 指定プロセスの出力オーディオデバイスを設定する。deviceId が null または空の場合はシステム既定に戻す。
    /// </summary>
    public static bool SetApplicationOutputDevice(uint processId, string? deviceId)
    {
        if (processId == 0) return false;

        IntPtr hDeviceId = IntPtr.Zero;
        try
        {
            if (!string.IsNullOrEmpty(deviceId))
            {
                string packedId = deviceId.StartsWith(@"\\?\SWD#MMDEVAPI#", StringComparison.OrdinalIgnoreCase)
                    ? deviceId
                    : $@"\\?\SWD#MMDEVAPI#{deviceId}#{DevInterfaceAudioRender}";
                WindowsCreateString(packedId, packedId.Length, out hDeviceId);
            }

            return WithAudioPolicyFactory((setFn, _, _) =>
            {
                int hr1 = setFn(processId, EDataFlow.eRender, ERole.eConsole, hDeviceId);
                int hr2 = setFn(processId, EDataFlow.eRender, ERole.eMultimedia, hDeviceId);
                int hr3 = setFn(processId, EDataFlow.eRender, ERole.eCommunications, hDeviceId);
                return hr1 == 0 || hr2 == 0 || hr3 == 0;
            });
        }
        catch
        {
            return false;
        }
        finally
        {
            if (hDeviceId != IntPtr.Zero)
            {
                WindowsDeleteString(hDeviceId);
            }
        }
    }

    /// <summary>
    /// 指定プロセスに個別設定されている出力デバイス ID（MMDevice.ID 形式）を取得する。未設定の場合は null。
    /// </summary>
    public static string? GetApplicationOutputDevice(uint processId)
    {
        if (processId == 0) return null;

        try
        {
            string? result = null;
            WithAudioPolicyFactory((_, getFn, _) =>
            {
                int hr = getFn(processId, EDataFlow.eRender, ERole.eMultimedia, out IntPtr hDeviceId);
                if (hr != 0 || hDeviceId == IntPtr.Zero)
                {
                    hr = getFn(processId, EDataFlow.eRender, ERole.eConsole, out hDeviceId);
                }

                if (hr == 0 && hDeviceId != IntPtr.Zero)
                {
                    try
                    {
                        IntPtr rawPtr = WindowsGetStringRawBuffer(hDeviceId, out uint len);
                        if (rawPtr != IntPtr.Zero && len > 0)
                        {
                            string raw = Marshal.PtrToStringUni(rawPtr, (int)len);
                            result = ExtractEndpointId(raw);
                        }
                    }
                    finally
                    {
                        WindowsDeleteString(hDeviceId);
                    }
                }
                return true;
            });
            return string.IsNullOrEmpty(result) ? null : result;
        }
        catch
        {
            return null;
        }
    }

    internal static string? ExtractEndpointId(string? rawDeviceId)
    {
        if (string.IsNullOrWhiteSpace(rawDeviceId)) return null;
        var match = EndpointIdRegex.Match(rawDeviceId);
        return match.Success ? match.Groups[1].Value : rawDeviceId;
    }

    private delegate int SetEndpointDelegate(uint pid, EDataFlow flow, ERole role, IntPtr deviceId);
    private delegate int GetEndpointDelegate(uint pid, EDataFlow flow, ERole role, out IntPtr deviceId);

    private static bool WithAudioPolicyFactory(Func<SetEndpointDelegate, GetEndpointDelegate, object, bool> action)
    {
        const string className = "Windows.Media.Internal.AudioPolicyConfig";
        if (WindowsCreateString(className, className.Length, out IntPtr hClassName) != 0 || hClassName == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            Guid iid21H2 = typeof(IAudioPolicyConfigFactoryVariantFor21H2).GUID;
            IntPtr factoryPtr = IntPtr.Zero;
            int hr = RoGetActivationFactory(hClassName, ref iid21H2, out factoryPtr);
            if (hr == 0 && factoryPtr != IntPtr.Zero)
            {
                try
                {
                    var factory = (IAudioPolicyConfigFactoryVariantFor21H2)Marshal.GetObjectForIUnknown(factoryPtr);
                    return action(factory.SetPersistedDefaultAudioEndpoint, factory.GetPersistedDefaultAudioEndpoint, factory);
                }
                finally
                {
                    Marshal.Release(factoryPtr);
                }
            }

            Guid iidDownlevel = typeof(IAudioPolicyConfigFactoryVariantForDownlevel).GUID;
            hr = RoGetActivationFactory(hClassName, ref iidDownlevel, out factoryPtr);
            if (hr == 0 && factoryPtr != IntPtr.Zero)
            {
                try
                {
                    var factory = (IAudioPolicyConfigFactoryVariantForDownlevel)Marshal.GetObjectForIUnknown(factoryPtr);
                    return action(factory.SetPersistedDefaultAudioEndpoint, factory.GetPersistedDefaultAudioEndpoint, factory);
                }
                finally
                {
                    Marshal.Release(factoryPtr);
                }
            }

            return false;
        }
        finally
        {
            WindowsDeleteString(hClassName);
        }
    }
}
