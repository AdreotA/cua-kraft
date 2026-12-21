using System.Runtime.InteropServices;

// Hand-written COM bindings for the part of UI Automation (UIAutomationCore) the agent uses. They replace the
// NuGet package Interop.UIAutomationClient: its interfaces rely on the built-in COM interop of the runtime, which does
// not exist in a NativeAOT program. The type and member names are the ones of that package, so the callers read the same.
//
// Every wrapper holds one interface pointer and calls through the vtable. The slot numbers are the positions in
// UIAutomationClient.h (0 to 2 are IUnknown). Arguments travel as pointer-sized integers, which is correct on 64-bit
// Windows only (int and pointer arguments use one register each, a POINT is passed packed in one, a VARIANT by
// reference); the constructor of CUIAutomation8 refuses to run in a 32-bit process.
// A failed HRESULT becomes the same exception the built-in interop threw (COMException, or the mapped .NET type).
namespace Interop.UIAutomationClient;

[Flags]
public enum TreeScope { TreeScope_None = 0, TreeScope_Element = 1, TreeScope_Children = 2, TreeScope_Descendants = 4, TreeScope_Subtree = 7, TreeScope_Parent = 8, TreeScope_Ancestors = 16 }
public enum AutomationElementMode { AutomationElementMode_None = 0, AutomationElementMode_Full = 1 }
public enum ScrollAmount { ScrollAmount_LargeDecrement = 0, ScrollAmount_SmallDecrement = 1, ScrollAmount_NoAmount = 2, ScrollAmount_LargeIncrement = 3, ScrollAmount_SmallIncrement = 4 }
public enum ToggleState { ToggleState_Off = 0, ToggleState_On = 1, ToggleState_Indeterminate = 2 }
public enum ExpandCollapseState { ExpandCollapseState_Collapsed = 0, ExpandCollapseState_Expanded = 1, ExpandCollapseState_PartiallyExpanded = 2, ExpandCollapseState_LeafNode = 3 }
public enum WindowVisualState { WindowVisualState_Normal = 0, WindowVisualState_Maximized = 1, WindowVisualState_Minimized = 2 }

public struct tagPOINT { public int x, y; }

/// One COM interface pointer; released when the wrapper is collected.
public unsafe class ComObject : IDisposable
{
    nint p;

    internal ComObject(nint p) { this.p = p; }
    ~ComObject() { Release(); }

    /// Releases the reference now instead of at the next finalizer run. Only for wrappers that do not escape (arrays,
    /// conditions, probe results): a call through a disposed wrapper throws ObjectDisposedException, it never touches
    /// the released pointer.
    public void Dispose() { Release(); GC.SuppressFinalize(this); }

    void Release() { nint q = Interlocked.Exchange(ref p, 0); if (q != 0) Marshal.Release(q); }

    internal static nint P(ComObject o) => o == null ? 0 : o.Live();
    nint Live() { nint q = Volatile.Read(ref p); if (q == 0) throw new ObjectDisposedException(GetType().Name); return q; }
    internal static void Check(int hr) { if (hr < 0) throw Marshal.GetExceptionForHR(hr, new IntPtr(-1)) ?? new COMException("COM call failed", hr); }

    /// Pointer of another interface of the same object (the caller owns the reference), 0 if it is not implemented.
    internal nint Query(Guid iid)
    {
        int hr = Marshal.QueryInterface(Live(), ref iid, out nint q);
        GC.KeepAlive(this);
        return hr < 0 ? 0 : q;
    }

    static nint Fn(nint q, int slot) => (*(nint**)q)[slot];

    // The wrapper must outlive the call: without KeepAlive the finalizer could release the pointer while it is in use.
    protected int Hr(int slot) { nint q = Live(); int hr = ((delegate* unmanaged[Stdcall]<nint, int>)Fn(q, slot))(q); GC.KeepAlive(this); return hr; }
    protected int Hr(int slot, nint a) { nint q = Live(); int hr = ((delegate* unmanaged[Stdcall]<nint, nint, int>)Fn(q, slot))(q, a); GC.KeepAlive(this); return hr; }
    protected int Hr(int slot, nint a, nint b) { nint q = Live(); int hr = ((delegate* unmanaged[Stdcall]<nint, nint, nint, int>)Fn(q, slot))(q, a, b); GC.KeepAlive(this); return hr; }
    protected int Hr(int slot, nint a, nint b, nint c) { nint q = Live(); int hr = ((delegate* unmanaged[Stdcall]<nint, nint, nint, nint, int>)Fn(q, slot))(q, a, b, c); GC.KeepAlive(this); return hr; }
    protected int Hr(int slot, nint a, nint b, nint c, nint d) { nint q = Live(); int hr = ((delegate* unmanaged[Stdcall]<nint, nint, nint, nint, nint, int>)Fn(q, slot))(q, a, b, c, d); GC.KeepAlive(this); return hr; }
    protected int HrD(int slot, double a) { nint q = Live(); int hr = ((delegate* unmanaged[Stdcall]<nint, double, int>)Fn(q, slot))(q, a); GC.KeepAlive(this); return hr; }

    protected void Call(int slot) => Check(Hr(slot));
    protected void Call(int slot, nint a) => Check(Hr(slot, a));
    protected int GetInt(int slot) { int v = 0; Check(Hr(slot, (nint)(&v))); return v; }
    protected uint GetUInt(int slot) { uint v = 0; Check(Hr(slot, (nint)(&v))); return v; }
    protected double GetDouble(int slot) { double v = 0; Check(Hr(slot, (nint)(&v))); return v; }
    protected nint GetPtr(int slot) { nint v = 0; Check(Hr(slot, (nint)(&v))); return v; }
    protected string GetString(int slot) { nint b = 0; Check(Hr(slot, (nint)(&b))); return Variant.TakeBstr(b); }

    internal static IUIAutomationElement ToElement(nint q) => q == 0 ? null : new IUIAutomationElement3(q);
    internal static IUIAutomationElementArray ToArray(nint q) => q == 0 ? null : new IUIAutomationElementArray(q);
    internal static IUIAutomationCondition ToCondition(nint q) => q == 0 ? null : new IUIAutomationCondition(q);
    internal static IUIAutomationTreeWalker ToWalker(nint q) => q == 0 ? null : new IUIAutomationTreeWalker(q);
}

/// VARIANT and SAFEARRAY conversion, limited to the types UI Automation properties use.
static unsafe class Variant
{
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    public struct Raw
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public nint ptr;
        [FieldOffset(8)] public long i8;
        [FieldOffset(8)] public int i4;
        [FieldOffset(8)] public short i2;
        [FieldOffset(8)] public byte u1;
        [FieldOffset(8)] public double r8;
        [FieldOffset(8)] public float r4;
    }

    const ushort VT_EMPTY = 0, VT_NULL = 1, VT_I2 = 2, VT_I4 = 3, VT_R4 = 4, VT_R8 = 5, VT_BSTR = 8, VT_DISPATCH = 9, VT_BOOL = 11,
        VT_UNKNOWN = 13, VT_I1 = 16, VT_UI1 = 17, VT_UI2 = 18, VT_UI4 = 19, VT_I8 = 20, VT_UI8 = 21, VT_INT = 22, VT_UINT = 23,
        VT_ARRAY = 0x2000;

    [DllImport("oleaut32.dll")] static extern int VariantClear(Raw* v);
    [DllImport("oleaut32.dll")] static extern nint SysAllocStringLen(char* s, uint len);
    [DllImport("oleaut32.dll")] static extern void SysFreeString(nint b);
    [DllImport("oleaut32.dll")] static extern uint SafeArrayGetDim(nint sa);
    [DllImport("oleaut32.dll")] static extern int SafeArrayGetLBound(nint sa, uint dim, out int bound);
    [DllImport("oleaut32.dll")] static extern int SafeArrayGetUBound(nint sa, uint dim, out int bound);
    [DllImport("oleaut32.dll")] static extern int SafeArrayAccessData(nint sa, out nint data);
    [DllImport("oleaut32.dll")] static extern int SafeArrayUnaccessData(nint sa);
    [DllImport("oleaut32.dll")] static extern int SafeArrayDestroy(nint sa);

    // Value UI Automation returns for a property the element does not support. The callers compare by reference, so
    // every VARIANT carrying this COM object maps to the one managed object.
    static nint notSupportedUnk;
    static object notSupported;

    public static object NotSupported(nint unk)
    {
        if (unk == 0) return null;
        if (notSupported == null) { notSupportedUnk = unk; notSupported = new ComObject(unk); }
        else Marshal.Release(unk);
        return notSupported;
    }

    public static nint AllocBstr(string s)
    {
        if (s == null) return 0;
        fixed (char* c = s) return SysAllocStringLen(c, (uint)s.Length);
    }

    public static void FreeBstr(nint b) { if (b != 0) SysFreeString(b); }

    /// Converts a BSTR the caller owns and frees it.
    public static string TakeBstr(nint b)
    {
        if (b == 0) return null;
        try { return Marshal.PtrToStringBSTR(b); } finally { SysFreeString(b); }
    }

    /// Fills a VARIANT for an input argument. Release it with Clear.
    public static Raw From(object value)
    {
        var v = new Raw();
        switch (value)
        {
            case null: v.vt = VT_EMPTY; break;
            case int i: v.vt = VT_I4; v.i4 = i; break;
            case bool b: v.vt = VT_BOOL; v.i2 = (short)(b ? -1 : 0); break;
            case string s: v.vt = VT_BSTR; v.ptr = AllocBstr(s); break;
            case double d: v.vt = VT_R8; v.r8 = d; break;
            default: throw new ArgumentException("Type " + value.GetType().Name + " cannot be passed as a VARIANT");
        }
        return v;
    }

    public static void Clear(ref Raw v) { fixed (Raw* q = &v) VariantClear(q); }

    /// Converts a VARIANT the caller owns and clears it.
    public static object Take(ref Raw v)
    {
        try { return ToObject(ref v); } finally { Clear(ref v); }
    }

    static object ToObject(ref Raw v)
    {
        if ((v.vt & VT_ARRAY) != 0) return ArrayOf(v.ptr, (ushort)(v.vt & 0x0FFF));
        switch (v.vt)
        {
            case VT_EMPTY: return null;
            case VT_NULL: return DBNull.Value;
            case VT_I2: return v.i2;
            case VT_I4: case VT_INT: return v.i4;
            case VT_R4: return v.r4;
            case VT_R8: return v.r8;
            case VT_BSTR: return v.ptr == 0 ? null : Marshal.PtrToStringBSTR(v.ptr);
            case VT_BOOL: return v.i2 != 0;
            case VT_I1: return (sbyte)v.u1;
            case VT_UI1: return v.u1;
            case VT_UI2: return (ushort)v.i2;
            case VT_UI4: case VT_UINT: return (uint)v.i4;
            case VT_I8: return v.i8;
            case VT_UI8: return (ulong)v.i8;
            case VT_UNKNOWN: case VT_DISPATCH: return FromUnknown(v.ptr);
            default: return null;
        }
    }

    // An object in a VARIANT: the "not supported" marker, an element (e.g. LabeledBy), or something the agent does not use.
    static object FromUnknown(nint unk)
    {
        if (unk == 0) return null;
        if (notSupported != null)
        {
            if (unk == notSupportedUnk) return notSupported;
            var iidUnknown = new Guid("00000000-0000-0000-C000-000000000046");
            if (Marshal.QueryInterface(unk, ref iidUnknown, out nint id) >= 0)
            {
                Marshal.Release(id);
                if (id == notSupportedUnk) return notSupported;
            }
        }
        var iid = IUIAutomationElement.IID;
        if (Marshal.QueryInterface(unk, ref iid, out nint el) >= 0) return ComObject.ToElement(el);
        Marshal.AddRef(unk);
        return new ComObject(unk);
    }

    static object ArrayOf(nint sa, ushort vt)
    {
        if (sa == 0 || SafeArrayGetDim(sa) != 1) return null;
        if (SafeArrayGetLBound(sa, 1, out int lo) < 0 || SafeArrayGetUBound(sa, 1, out int hi) < 0) return null;
        int n = Math.Max(0, hi - lo + 1);
        if (SafeArrayAccessData(sa, out nint data) < 0) return null;
        try
        {
            switch (vt)
            {
                case VT_I4: case VT_INT: { var a = new int[n]; new ReadOnlySpan<int>((void*)data, n).CopyTo(a); return a; }
                case VT_R8: { var a = new double[n]; new ReadOnlySpan<double>((void*)data, n).CopyTo(a); return a; }
                case VT_BSTR:
                {
                    var a = new string[n];
                    for (int i = 0; i < n; i++) { nint b = ((nint*)data)[i]; a[i] = b == 0 ? null : Marshal.PtrToStringBSTR(b); }
                    return a;
                }
                case VT_UNKNOWN: case VT_DISPATCH:
                {
                    var a = new object[n];
                    for (int i = 0; i < n; i++) a[i] = FromUnknown(((nint*)data)[i]);
                    return a;
                }
                default: return null;
            }
        }
        finally { SafeArrayUnaccessData(sa); }
    }

    /// Converts a SAFEARRAY of int the caller owns and destroys it.
    public static int[] TakeIntArray(nint sa)
    {
        if (sa == 0) return null;
        try { return ArrayOf(sa, VT_I4) as int[]; } finally { SafeArrayDestroy(sa); }
    }
}

public class IUIAutomationCondition : ComObject
{
    internal IUIAutomationCondition(nint p) : base(p) { }
}

public unsafe class IUIAutomationCacheRequest : ComObject
{
    internal IUIAutomationCacheRequest(nint p) : base(p) { }

    public void AddProperty(int propertyId) => Call(3, propertyId);
    public void AddPattern(int patternId) => Call(4, patternId);
    public TreeScope TreeScope { get => (TreeScope)GetInt(6); set => Call(7, (int)value); }
    public IUIAutomationCondition TreeFilter
    {
        get => ToCondition(GetPtr(8));
        set { Call(9, P(value)); GC.KeepAlive(value); }
    }
    public AutomationElementMode AutomationElementMode { get => (AutomationElementMode)GetInt(10); set => Call(11, (int)value); }
}

public unsafe class IUIAutomationElementArray : ComObject
{
    internal IUIAutomationElementArray(nint p) : base(p) { }

    public int Length => GetInt(3);
    public IUIAutomationElement GetElement(int index) { nint r = 0; Check(Hr(4, index, (nint)(&r))); return ToElement(r); }
}

public unsafe class IUIAutomationTreeWalker : ComObject
{
    internal IUIAutomationTreeWalker(nint p) : base(p) { }

    IUIAutomationElement Step(int slot, IUIAutomationElement element)
    {
        nint r = 0;
        Check(Hr(slot, P(element), (nint)(&r)));
        GC.KeepAlive(element);
        return ToElement(r);
    }

    IUIAutomationElement Step(int slot, IUIAutomationElement element, IUIAutomationCacheRequest cacheRequest)
    {
        nint r = 0;
        Check(Hr(slot, P(element), P(cacheRequest), (nint)(&r)));
        GC.KeepAlive(element); GC.KeepAlive(cacheRequest);
        return ToElement(r);
    }

    public IUIAutomationElement GetParentElement(IUIAutomationElement element) => Step(3, element);
    public IUIAutomationElement GetFirstChildElement(IUIAutomationElement element) => Step(4, element);
    public IUIAutomationElement GetLastChildElement(IUIAutomationElement element) => Step(5, element);
    public IUIAutomationElement GetNextSiblingElement(IUIAutomationElement element) => Step(6, element);
    public IUIAutomationElement GetPreviousSiblingElement(IUIAutomationElement element) => Step(7, element);
    public IUIAutomationElement GetParentElementBuildCache(IUIAutomationElement element, IUIAutomationCacheRequest cacheRequest) => Step(9, element, cacheRequest);
    public IUIAutomationElement GetFirstChildElementBuildCache(IUIAutomationElement element, IUIAutomationCacheRequest cacheRequest) => Step(10, element, cacheRequest);
    public IUIAutomationElement GetLastChildElementBuildCache(IUIAutomationElement element, IUIAutomationCacheRequest cacheRequest) => Step(11, element, cacheRequest);
    public IUIAutomationElement GetNextSiblingElementBuildCache(IUIAutomationElement element, IUIAutomationCacheRequest cacheRequest) => Step(12, element, cacheRequest);
    public IUIAutomationElement GetPreviousSiblingElementBuildCache(IUIAutomationElement element, IUIAutomationCacheRequest cacheRequest) => Step(13, element, cacheRequest);
}

public unsafe class IUIAutomationElement : ComObject
{
    internal static readonly Guid IID = new("d22108aa-8ac5-49a5-837b-37bbb3d7591e");

    internal IUIAutomationElement(nint p) : base(p) { }

    public void SetFocus() => Call(3);
    public System.Array GetRuntimeId() { nint sa = 0; Check(Hr(4, (nint)(&sa))); return Variant.TakeIntArray(sa); }

    public IUIAutomationElement FindFirst(TreeScope scope, IUIAutomationCondition condition)
    {
        nint r = 0; Check(Hr(5, (int)scope, P(condition), (nint)(&r))); GC.KeepAlive(condition); return ToElement(r);
    }
    public IUIAutomationElementArray FindAll(TreeScope scope, IUIAutomationCondition condition)
    {
        nint r = 0; Check(Hr(6, (int)scope, P(condition), (nint)(&r))); GC.KeepAlive(condition); return ToArray(r);
    }
    public IUIAutomationElement FindFirstBuildCache(TreeScope scope, IUIAutomationCondition condition, IUIAutomationCacheRequest cacheRequest)
    {
        nint r = 0; Check(Hr(7, (int)scope, P(condition), P(cacheRequest), (nint)(&r)));
        GC.KeepAlive(condition); GC.KeepAlive(cacheRequest); return ToElement(r);
    }
    public IUIAutomationElementArray FindAllBuildCache(TreeScope scope, IUIAutomationCondition condition, IUIAutomationCacheRequest cacheRequest)
    {
        nint r = 0; Check(Hr(8, (int)scope, P(condition), P(cacheRequest), (nint)(&r)));
        GC.KeepAlive(condition); GC.KeepAlive(cacheRequest); return ToArray(r);
    }
    public IUIAutomationElement BuildUpdatedCache(IUIAutomationCacheRequest cacheRequest)
    {
        nint r = 0; Check(Hr(9, P(cacheRequest), (nint)(&r))); GC.KeepAlive(cacheRequest); return ToElement(r);
    }

    object Property(int slot, int propertyId)
    {
        var v = new Variant.Raw();
        Check(Hr(slot, propertyId, (nint)(&v)));
        return Variant.Take(ref v);
    }
    public object GetCurrentPropertyValue(int propertyId) => Property(10, propertyId);
    public object GetCachedPropertyValue(int propertyId) => Property(12, propertyId);

    // The typed wrapper of a control pattern, null if the element does not offer it. Other patterns come as plain objects.
    object Pattern(int slot, int patternId)
    {
        nint r = 0;
        if (Patterns.Known(patternId, out var iid))
        {
            Check(Hr(slot, patternId, (nint)(&iid), (nint)(&r)));
            return Patterns.Wrap(patternId, r);
        }
        Check(Hr(slot + 2, patternId, (nint)(&r)));
        return r == 0 ? null : new ComObject(r);
    }
    public object GetCurrentPattern(int patternId) => Pattern(14, patternId);
    public object GetCachedPattern(int patternId) => Pattern(15, patternId);

    public IUIAutomationElement GetCachedParent() => ToElement(GetPtr(18));
    public IUIAutomationElementArray GetCachedChildren() => ToArray(GetPtr(19));

    public int CurrentProcessId => GetInt(20);
    public int CurrentControlType => GetInt(21);
    public string CurrentLocalizedControlType => GetString(22);
    public string CurrentName => GetString(23);
    public int CurrentHasKeyboardFocus => GetInt(26);
    public int CurrentIsKeyboardFocusable => GetInt(27);
    public int CurrentIsEnabled => GetInt(28);
    public string CurrentAutomationId => GetString(29);
    public string CurrentClassName => GetString(30);
    public string CurrentHelpText => GetString(31);
    public int CurrentIsPassword => GetInt(35);
    public IntPtr CurrentNativeWindowHandle => GetPtr(36);
    public int CurrentIsOffscreen => GetInt(38);
    public string CurrentFrameworkId => GetString(40);
    public string CurrentProviderDescription => GetString(51);
    public int CachedProcessId => GetInt(52);
    public int CachedControlType => GetInt(53);
    public string CachedLocalizedControlType => GetString(54);
    public string CachedName => GetString(55);
    public int CachedHasKeyboardFocus => GetInt(58);
    public int CachedIsKeyboardFocusable => GetInt(59);
    public int CachedIsEnabled => GetInt(60);
    public string CachedAutomationId => GetString(61);
    public string CachedClassName => GetString(62);
    public string CachedHelpText => GetString(63);
    public int CachedIsPassword => GetInt(67);
    public IntPtr CachedNativeWindowHandle => GetPtr(68);
    public int CachedIsOffscreen => GetInt(70);
    public string CachedFrameworkId => GetString(72);
    public string CachedProviderDescription => GetString(83);
}

// Every element wrapper is created as this type, so the cast the callers use for ShowContextMenu always compiles and
// succeeds; whether the object really implements IUIAutomationElement3 (Windows 8.1 and later) shows at the call.
public sealed class IUIAutomationElement3 : IUIAutomationElement
{
    static readonly Guid IID3 = new("8471df34-aee0-4a01-a7de-7db9af12c296");

    internal IUIAutomationElement3(nint p) : base(p) { }

    public void ShowContextMenu()
    {
        nint q = Query(IID3);
        if (q == 0) throw new InvalidCastException("The element does not implement IUIAutomationElement3");
        new Slot91(q).Run();
    }

    sealed class Slot91 : ComObject
    {
        public Slot91(nint p) : base(p) { }
        public void Run() => Call(91);
    }
}

static class Patterns
{
    static readonly Dictionary<int, (Guid iid, Func<nint, ComObject> wrap)> known = new()
    {
        [10000] = (new("fb377fbe-8ea6-46d5-9c73-6499642d3059"), q => new IUIAutomationInvokePattern(q)),
        [10001] = (new("5ed5202e-b2ac-47a6-b638-4b0bf140d78e"), q => new IUIAutomationSelectionPattern(q)),
        [10002] = (new("a94cd8b1-0844-4cd6-9d2d-640537ab39e9"), q => new IUIAutomationValuePattern(q)),
        [10003] = (new("59213f4f-7346-49e5-b120-80555987a148"), q => new IUIAutomationRangeValuePattern(q)),
        [10004] = (new("88f4d42a-e881-459d-a77c-73bbbb7e02dc"), q => new IUIAutomationScrollPattern(q)),
        [10005] = (new("619be086-1f4e-4ee4-bafa-210128738730"), q => new IUIAutomationExpandCollapsePattern(q)),
        [10009] = (new("0faef453-9208-43ef-bbb2-3b485177864f"), q => new IUIAutomationWindowPattern(q)),
        [10010] = (new("a8efa66a-0fda-421a-9194-38021f3578ea"), q => new IUIAutomationSelectionItemPattern(q)),
        [10015] = (new("94cf8058-9b8d-4ab9-8bfd-4cd0a33c8c70"), q => new IUIAutomationTogglePattern(q)),
        [10017] = (new("b488300f-d015-4f19-9c29-bb595e3645ef"), q => new IUIAutomationScrollItemPattern(q)),
        [10018] = (new("828055ad-355b-4435-86d5-3b51c14a9b1b"), q => new IUIAutomationLegacyIAccessiblePattern(q)),
    };

    public static bool Known(int patternId, out Guid iid)
    {
        bool ok = known.TryGetValue(patternId, out var k);
        iid = k.iid;
        return ok;
    }

    public static ComObject Wrap(int patternId, nint q) => q == 0 ? null : known[patternId].wrap(q);
}

public class IUIAutomationInvokePattern : ComObject
{
    internal IUIAutomationInvokePattern(nint p) : base(p) { }
    public void Invoke() => Call(3);
}

public unsafe class IUIAutomationSelectionPattern : ComObject
{
    internal IUIAutomationSelectionPattern(nint p) : base(p) { }
    public IUIAutomationElementArray GetCurrentSelection() => ToArray(GetPtr(3));
    public int CurrentCanSelectMultiple => GetInt(4);
    public int CurrentIsSelectionRequired => GetInt(5);
}

public unsafe class IUIAutomationValuePattern : ComObject
{
    internal IUIAutomationValuePattern(nint p) : base(p) { }
    public void SetValue(string val)
    {
        nint b = Variant.AllocBstr(val);
        try { Call(3, b); } finally { Variant.FreeBstr(b); }
    }
    public string CurrentValue => GetString(4);
    public int CurrentIsReadOnly => GetInt(5);
}

public class IUIAutomationRangeValuePattern : ComObject
{
    internal IUIAutomationRangeValuePattern(nint p) : base(p) { }
    public void SetValue(double val) => Check(HrD(3, val));
    public double CurrentValue => GetDouble(4);
    public int CurrentIsReadOnly => GetInt(5);
    public double CurrentMaximum => GetDouble(6);
    public double CurrentMinimum => GetDouble(7);
    public double CurrentLargeChange => GetDouble(8);
    public double CurrentSmallChange => GetDouble(9);
}

public class IUIAutomationScrollPattern : ComObject
{
    internal IUIAutomationScrollPattern(nint p) : base(p) { }
    public void Scroll(ScrollAmount horizontalAmount, ScrollAmount verticalAmount) => Check(Hr(3, (int)horizontalAmount, (int)verticalAmount));
    public double CurrentHorizontalScrollPercent => GetDouble(5);
    public double CurrentVerticalScrollPercent => GetDouble(6);
    public double CurrentHorizontalViewSize => GetDouble(7);
    public double CurrentVerticalViewSize => GetDouble(8);
    public int CurrentHorizontallyScrollable => GetInt(9);
    public int CurrentVerticallyScrollable => GetInt(10);
}

public class IUIAutomationExpandCollapsePattern : ComObject
{
    internal IUIAutomationExpandCollapsePattern(nint p) : base(p) { }
    public void Expand() => Call(3);
    public void Collapse() => Call(4);
    public ExpandCollapseState CurrentExpandCollapseState => (ExpandCollapseState)GetInt(5);
}

public class IUIAutomationWindowPattern : ComObject
{
    internal IUIAutomationWindowPattern(nint p) : base(p) { }
    public void Close() => Call(3);
    public void SetWindowVisualState(WindowVisualState state) => Call(5, (int)state);
    public int CurrentCanMaximize => GetInt(6);
    public int CurrentCanMinimize => GetInt(7);
    public int CurrentIsModal => GetInt(8);
    public int CurrentIsTopmost => GetInt(9);
    public WindowVisualState CurrentWindowVisualState => (WindowVisualState)GetInt(10);
}

public class IUIAutomationSelectionItemPattern : ComObject
{
    internal IUIAutomationSelectionItemPattern(nint p) : base(p) { }
    public void Select() => Call(3);
    public void AddToSelection() => Call(4);
    public void RemoveFromSelection() => Call(5);
    public int CurrentIsSelected => GetInt(6);
    public IUIAutomationElement CurrentSelectionContainer => ToElement(GetPtr(7));
}

public class IUIAutomationTogglePattern : ComObject
{
    internal IUIAutomationTogglePattern(nint p) : base(p) { }
    public void Toggle() => Call(3);
    public ToggleState CurrentToggleState => (ToggleState)GetInt(4);
}

public class IUIAutomationScrollItemPattern : ComObject
{
    internal IUIAutomationScrollItemPattern(nint p) : base(p) { }
    public void ScrollIntoView() => Call(3);
}

public unsafe class IUIAutomationLegacyIAccessiblePattern : ComObject
{
    internal IUIAutomationLegacyIAccessiblePattern(nint p) : base(p) { }
    public void Select(int flagsSelect) => Call(3, flagsSelect);
    public void DoDefaultAction() => Call(4);
    public void SetValue(string szValue) { fixed (char* c = szValue) Call(5, (nint)c); }
    public int CurrentChildId => GetInt(6);
    public string CurrentName => GetString(7);
    public string CurrentValue => GetString(8);
    public string CurrentDescription => GetString(9);
    public uint CurrentRole => GetUInt(10);
    public uint CurrentState => GetUInt(11);
    public string CurrentHelp => GetString(12);
    public string CurrentKeyboardShortcut => GetString(13);
    public IUIAutomationElementArray GetCurrentSelection() => ToArray(GetPtr(14));
    public string CurrentDefaultAction => GetString(15);
}

public unsafe class IUIAutomation : ComObject
{
    internal IUIAutomation(nint p) : base(p) { }

    public int CompareElements(IUIAutomationElement el1, IUIAutomationElement el2)
    {
        int same = 0;
        Check(Hr(3, P(el1), P(el2), (nint)(&same)));
        GC.KeepAlive(el1); GC.KeepAlive(el2);
        return same;
    }

    public IUIAutomationElement GetRootElement() => ToElement(GetPtr(5));
    public IUIAutomationElement ElementFromHandle(IntPtr hwnd) { nint r = 0; Check(Hr(6, hwnd, (nint)(&r))); return ToElement(r); }
    public IUIAutomationElement ElementFromPoint(tagPOINT pt) { nint r = 0; Check(Hr(7, Pack(pt), (nint)(&r))); return ToElement(r); }
    public IUIAutomationElement GetFocusedElement() => ToElement(GetPtr(8));
    public IUIAutomationElement GetRootElementBuildCache(IUIAutomationCacheRequest cacheRequest)
    {
        nint r = 0; Check(Hr(9, P(cacheRequest), (nint)(&r))); GC.KeepAlive(cacheRequest); return ToElement(r);
    }
    public IUIAutomationElement ElementFromHandleBuildCache(IntPtr hwnd, IUIAutomationCacheRequest cacheRequest)
    {
        nint r = 0; Check(Hr(10, hwnd, P(cacheRequest), (nint)(&r))); GC.KeepAlive(cacheRequest); return ToElement(r);
    }
    public IUIAutomationElement ElementFromPointBuildCache(tagPOINT pt, IUIAutomationCacheRequest cacheRequest)
    {
        nint r = 0; Check(Hr(11, Pack(pt), P(cacheRequest), (nint)(&r))); GC.KeepAlive(cacheRequest); return ToElement(r);
    }
    public IUIAutomationElement GetFocusedElementBuildCache(IUIAutomationCacheRequest cacheRequest)
    {
        nint r = 0; Check(Hr(12, P(cacheRequest), (nint)(&r))); GC.KeepAlive(cacheRequest); return ToElement(r);
    }

    public IUIAutomationTreeWalker ControlViewWalker => ToWalker(GetPtr(14));
    public IUIAutomationTreeWalker ContentViewWalker => ToWalker(GetPtr(15));
    public IUIAutomationTreeWalker RawViewWalker => ToWalker(GetPtr(16));
    public IUIAutomationCondition RawViewCondition => ToCondition(GetPtr(17));
    public IUIAutomationCondition ControlViewCondition => ToCondition(GetPtr(18));

    public IUIAutomationCacheRequest CreateCacheRequest() { nint r = GetPtr(20); return r == 0 ? null : new IUIAutomationCacheRequest(r); }
    public IUIAutomationCondition CreateTrueCondition() => ToCondition(GetPtr(21));

    public IUIAutomationCondition CreatePropertyCondition(int propertyId, object value)
    {
        var v = Variant.From(value);
        try { nint r = 0; Check(Hr(23, propertyId, (nint)(&v), (nint)(&r))); return ToCondition(r); }
        finally { Variant.Clear(ref v); }
    }

    IUIAutomationCondition Combine(int slot, IUIAutomationCondition condition1, IUIAutomationCondition condition2)
    {
        nint r = 0;
        Check(Hr(slot, P(condition1), P(condition2), (nint)(&r)));
        GC.KeepAlive(condition1); GC.KeepAlive(condition2);
        return ToCondition(r);
    }
    public IUIAutomationCondition CreateAndCondition(IUIAutomationCondition condition1, IUIAutomationCondition condition2) => Combine(25, condition1, condition2);
    public IUIAutomationCondition CreateOrCondition(IUIAutomationCondition condition1, IUIAutomationCondition condition2) => Combine(28, condition1, condition2);
    public IUIAutomationCondition CreateNotCondition(IUIAutomationCondition condition)
    {
        nint r = 0; Check(Hr(31, P(condition), (nint)(&r))); GC.KeepAlive(condition); return ToCondition(r);
    }

    public object ReservedNotSupportedValue => Variant.NotSupported(GetPtr(54));

    // POINT by value: x in the low half, y in the high half of one register
    static nint Pack(tagPOINT pt) => (nint)((uint)pt.x | ((long)pt.y << 32));
}

public class IUIAutomation2 : IUIAutomation
{
    internal IUIAutomation2(nint p) : base(p) { }

    public int AutoSetFocus { get => GetInt(58); set => Call(59, value); }
    public uint ConnectionTimeout { get => GetUInt(60); set => Call(61, (nint)value); }
    public uint TransactionTimeout { get => GetUInt(62); set => Call(63, (nint)value); }
}

/// The UI Automation client object of Windows 8 and later (CLSID CUIAutomation8).
public sealed class CUIAutomation8 : IUIAutomation2
{
    [DllImport("ole32.dll")] static extern int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint obj);
    [DllImport("ole32.dll")] static extern int CoIncrementMTAUsage(out nint cookie);

    static bool mta;

    public CUIAutomation8() : base(Create()) { }

    static nint Create()
    {
        if (IntPtr.Size != 8) throw new PlatformNotSupportedException("The UI Automation bindings need a 64-bit process");
        // The built-in interop initialised COM on every thread by itself. Here the process keeps the multithreaded
        // apartment alive once; threads that never initialised COM (worker threads) then belong to it implicitly.
        if (!mta) { CoIncrementMTAUsage(out _); mta = true; }
        Check(CoCreateInstance(new Guid("e22ad333-b25f-460c-83d0-0581107395c9"), 0, 1 /* CLSCTX_INPROC_SERVER */,
            new Guid("34723aff-0c9d-49d0-9896-7ab52df8cd8a"), out nint p));
        return p;
    }
}
