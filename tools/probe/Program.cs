using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Windows.Foundation;
using Windows.Media;

internal static class Probe
{
    [ComImport, Guid("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMemoryBufferByteAccess
    {
        void GetBuffer(out IntPtr buffer, out uint capacity);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GetBufferFn(IntPtr self, out IntPtr buffer, out uint capacity);

    private static void Main()
    {
        Console.OutputEncoding = Encoding.UTF8;

        var frame = new AudioFrame(64);
        var buffer = frame.LockBuffer(AudioBufferAccessMode.Write);
        buffer.Length = 64;
        var reference = buffer.CreateReference();

        Console.WriteLine("ref type   = " + reference.GetType().FullName);
        Console.WriteLine("ref asm    = " + reference.GetType().Assembly.GetName().Name);
        foreach (var i in reference.GetType().GetInterfaces())
            Console.WriteLine("  iface    = " + i.FullName);

        // 1 直接强转
        TryDirect(reference);

        // 2 IWinRTObject.NativeObject.ThisPtr
        TryThisPtr(reference);

        // 3 MarshalInspectable.FromManaged
        TryFromManaged(reference);

        // 4 Marshal.GetIUnknownForObject
        TryGetIUnknown(reference);

        Console.WriteLine();
        Console.WriteLine("--- cs module types ---");
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (!asm.GetName().Name.Contains("WinRT", StringComparison.OrdinalIgnoreCase)) continue;
            Console.WriteLine("asm " + asm.GetName().FullName);
            Type[] types;
            try { types = asm.GetExportedTypes(); } catch { continue; }
            foreach (var t in types)
            {
                if (t.Name.Contains("MarshalInspectable") || t.Name == "IWinRTObject" ||
                    t.Name == "IObjectReference" || t.Name == "ObjectReference`1")
                    Console.WriteLine("  type " + t.FullName);
            }
        }
    }

    private static void TryDirect(IMemoryBufferReference reference)
    {
        try
        {
            var access = (IMemoryBufferByteAccess)(object)reference;
            access.GetBuffer(out var p, out var cap);
            Console.WriteLine($"[1] direct cast : OK p=0x{p.ToInt64():X} cap={cap}");
        }
        catch (Exception ex)
        {
            Console.WriteLine("[1] direct cast : " + ex.GetType().Name + " " + ex.Message);
        }
    }

    private static void TryThisPtr(IMemoryBufferReference reference)
    {
        var iwrt = reference.GetType().GetInterface("WinRT.IWinRTObject");
        if (iwrt is null)
        {
            Console.WriteLine("[2] ThisPtr     : 未实现 WinRT.IWinRTObject");
            return;
        }

        var nativeProp = iwrt.GetProperty("NativeObject");
        Console.WriteLine("[2] NativeObject prop = " + (nativeProp?.PropertyType.FullName ?? "null"));

        var native = nativeProp?.GetValue(reference);
        if (native is null)
        {
            Console.WriteLine("[2] ThisPtr     : NativeObject 为 null");
            return;
        }

        Console.WriteLine("[2] native type = " + native.GetType().FullName);
        foreach (var p in native.GetType().GetProperties())
            Console.WriteLine("      prop " + p.PropertyType.Name + " " + p.Name);

        var thisPtrProp = native.GetType().GetProperty("ThisPtr")
                          ?? native.GetType().GetInterface("WinRT.IObjectReference")?.GetProperty("ThisPtr");
        if (thisPtrProp?.GetValue(native) is not IntPtr nativePtr || nativePtr == IntPtr.Zero)
        {
            Console.WriteLine("[2] ThisPtr     : 拿不到 ThisPtr");
            return;
        }

        Console.WriteLine($"[2] nativePtr    = 0x{nativePtr.ToInt64():X}");
        Query(nativePtr, "[2] ThisPtr", false);
    }

    private static void TryFromManaged(IMemoryBufferReference reference)
    {
        MethodInfo method = null;
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type t;
            try { t = asm.GetType("WinRT.MarshalInspectable`1"); } catch { continue; }
            if (t is null) continue;
            try
            {
                var closed = t.MakeGenericType(typeof(object));
                method = closed.GetMethod("FromManaged", new[] { typeof(object) }) ?? closed.GetMethod("FromManaged");
                if (method is not null) break;
            }
            catch { }
        }

        if (method is null)
        {
            Console.WriteLine("[3] FromManaged  : 找不到 WinRT.MarshalInspectable<object>.FromManaged");
            return;
        }

        try
        {
            if (method.Invoke(null, new object[] { reference }) is IntPtr p && p != IntPtr.Zero)
            {
                Console.WriteLine($"[3] FromManaged  : p=0x{p.ToInt64():X}");
                Query(p, "[3] FromManaged", true);
            }
            else
            {
                Console.WriteLine("[3] FromManaged  : 返回空指针");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("[3] FromManaged  : " + ex.GetType().Name + " " + (ex.InnerException?.Message ?? ex.Message));
        }
    }

    private static void TryGetIUnknown(IMemoryBufferReference reference)
    {
        try
        {
            var p = Marshal.GetIUnknownForObject(reference);
            Console.WriteLine($"[4] GetIUnknown  : p=0x{p.ToInt64():X}");
            Query(p, "[4] GetIUnknown", true);
        }
        catch (Exception ex)
        {
            Console.WriteLine("[4] GetIUnknown  : " + ex.GetType().Name + " " + ex.Message);
        }
    }

    private static void Query(IntPtr unknown, string tag, bool owned)
    {
        var iid = typeof(IMemoryBufferByteAccess).GUID;
        var hr = Marshal.QueryInterface(unknown, ref iid, out var access);
        if (hr != 0 || access == IntPtr.Zero)
        {
            Console.WriteLine($"    QI = 0x{hr:X8} (E_NOINTERFACE = 0x80004002)");
        }
        else
        {
            var vtable = Marshal.ReadIntPtr(access);
            var slot = Marshal.ReadIntPtr(vtable, 3 * IntPtr.Size);
            var getBuffer = (GetBufferFn)Marshal.GetDelegateForFunctionPointer(slot, typeof(GetBufferFn));
            getBuffer(access, out var dataPtr, out var capacity);
            Console.WriteLine($"    QI ok -> GetBuffer p=0x{dataPtr.ToInt64():X} cap={capacity}");
            Marshal.Release(access);
        }

        if (owned) Marshal.Release(unknown);
    }
}