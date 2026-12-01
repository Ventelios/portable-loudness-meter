using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace LoudnessMeter.Interop;

/// <summary>Lightweight view over an active render endpoint.</summary>
internal sealed record AudioEndpoint(string Id, string Name);

internal static class AudioDeviceList
{
    private static readonly PROPERTYKEY PkeyDeviceFriendlyName = new()
    {
        FormatId = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
        PropertyId = 14
    };

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PROP_VARIANT pvar);

    public static List<AudioEndpoint> GetRenderEndpoints()
    {
        var result = new List<AudioEndpoint>();

        Type? comType = Type.GetTypeFromCLSID(Wasapi.ClsidMMDeviceEnumerator);
        if (comType is null) return result;

        var enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(comType)!;
        try
        {
            if (enumerator.EnumAudioEndpoints(Wasapi.E_RENDER, Wasapi.DEVICE_STATE_ACTIVE, out IMMDeviceCollection collection) < 0)
                return result;

            try
            {
                if (collection.GetCount(out uint count) < 0) return result;

                for (uint i = 0; i < count; i++)
                {
                    if (collection.Item(i, out IMMDevice device) < 0) continue;
                    try
                    {
                        string id = string.Empty;
                        device.GetId(out id);
                        result.Add(new AudioEndpoint(id ?? string.Empty, ReadName(device) ?? id ?? "unknown"));
                    }
                    finally
                    {
                        Release(device);
                    }
                }
            }
            finally
            {
                Release(collection);
            }
        }
        finally
        {
            Release(enumerator);
        }

        return result;
    }

    private static string? ReadName(IMMDevice device)
    {
        if (device.OpenPropertyStore(Wasapi.STGM_READ, out IntPtr storePtr) < 0) return null;

        IPropertyStore? store = null;
        try
        {
            store = (IPropertyStore)Marshal.GetObjectForIUnknown(storePtr);
            PROPERTYKEY key = PkeyDeviceFriendlyName;

            if (store.GetValue(ref key, out PROP_VARIANT variant) < 0) return null;
            try
            {
                if (variant.VarType != Wasapi.VT_LPWSTR || variant.Pointer == IntPtr.Zero) return null;
                return Marshal.PtrToStringUni(variant.Pointer);
            }
            finally
            {
                PropVariantClear(ref variant);
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            if (store is not null) Release(store);
            Marshal.Release(storePtr);
        }
    }

    private static void Release(object? comObject)
    {
        if (comObject is null) return;
        try
        {
            if (Marshal.IsComObject(comObject)) Marshal.ReleaseComObject(comObject);
        }
        catch { /* ignore */ }
    }
}
