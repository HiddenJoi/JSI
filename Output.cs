using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

// A temporary set of shortcuts. No keyboard hook or clipboard access.
internal sealed class Output : IDisposable
{
    internal const string Hint = "В редакторе удерживайте Ctrl. Одно нажатие — один символ ответа.";
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window,out int pid);
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hwnd,int id,uint mod,uint key);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hwnd,int id);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] static extern uint SendInput(uint count,Input[] inputs,int size);
    [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint thread,ref GuiInfo info);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd,StringBuilder name,int size);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern IntPtr SendMessageTimeout(
        IntPtr hwnd,uint msg,IntPtr wp,string data,uint flags,uint timeout,out IntPtr result);

    [StructLayout(LayoutKind.Sequential)]
    struct GuiInfo {
        internal uint size,flags;
        internal IntPtr active,focus,capture,menu,move,caret;
        internal int left,top,right,bottom;
    }

    // A native editor can consume a whole burst as text without toggling Ctrl.
    static IntPtr FocusedEdit(IntPtr window)
    {
        int pid;
        uint tid=GetWindowThreadProcessId(window,out pid);
        var info=new GuiInfo { size=(uint)Marshal.SizeOf(typeof(GuiInfo)) };
        if (tid==0 || !GetGUIThreadInfo(tid,ref info) || info.active!=window || info.focus==IntPtr.Zero)
            return IntPtr.Zero;
        var cls=new StringBuilder(128);
        GetClassName(info.focus,cls,cls.Capacity);
        string name=cls.ToString();
        return name.Equals("Edit",StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("RichEdit",StringComparison.OrdinalIgnoreCase) ? info.focus : IntPtr.Zero;
    }

    static bool Insert(IntPtr edit,string chunk)
    {
        IntPtr result;
        const uint EM_REPLACESEL=0xC2;
        return SendMessageTimeout(edit,EM_REPLACESEL,new IntPtr(1),
            chunk.Replace("\n","\r\n"),0x0003,500,out result)!=IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Keyboard { public ushort vk,scan; public uint flags,time; public UIntPtr extra; }
    [StructLayout(LayoutKind.Sequential)]
    struct Mouse { public int x,y; public uint data,flags,time; public UIntPtr extra; }
    [StructLayout(LayoutKind.Explicit)]
    internal struct Union {
        [FieldOffset(0)] internal Keyboard key;
        [FieldOffset(0)] Mouse mouse;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Input {
        public uint type;
        public Union data;
        public Input(int vk,int scan,int flags) {
            type = 1;
            data = new Union { key = new Keyboard {vk = (ushort)vk,scan = (ushort)scan,flags = (uint)flags} };
        }
    }

    internal static Input[] Sequence(string symbol, bool left, bool right, bool editorEnter=false)
    {
        var list = new List<Input>();
        if (left) list.Add(new Input(0xA2,0,2));
        if (right) list.Add(new Input(0xA3,0,3));
        foreach (char ch in symbol)
        {
            if (ch=='\n' && editorEnter)
            {
                list.Add(new Input(13,28,0));
                list.Add(new Input(13,28,2));
                continue;
            }
            int code = ch == '\n' ? '\r' : ch;
            list.Add(new Input(0,code,4));
            list.Add(new Input(0,code,6));
        }
        if (right) list.Add(new Input(0xA3,0,1));
        if (left) list.Add(new Input(0xA2,0,0));
        return list.ToArray();
    }

    internal static bool Send(string text,IntPtr target)
    {
        if (GetAsyncKeyState(0x12)<0 || GetAsyncKeyState(0x5B)<0 || GetAsyncKeyState(0x5C)<0) return false;
        bool enter = text=="\n" && NeedsEnter(target);
        var seq = Sequence(text, GetAsyncKeyState(0xA2)<0, GetAsyncKeyState(0xA3)<0,enter);
        if (GetForegroundWindow()!=target) return false;
        return SendInput((uint)seq.Length,seq,Marshal.SizeOf(typeof(Input))) == seq.Length;
    }

    internal static bool EditorEnter(string name)
    {
        switch (name.ToLowerInvariant())
        {
            case "clion": case "clion64": case "java": case "javaw":
            case "notepad": case "notepad++":
            case "code": case "sublime_text": case "devenv": case "idea64":
            case "pycharm64": case "rider64": return true;
            default: return false;
        }
    }

    static bool NeedsEnter(IntPtr window)
    {
        int pid;
        if (window == IntPtr.Zero || GetWindowThreadProcessId(window, out pid) == 0) return false;
        try { using (var p=Process.GetProcessById(pid)) return EditorEnter(p.ProcessName); }
        catch { return false; }
    }

    static IEnumerable<int> KeysForSteps()
    {
        // Normal text and navigation keys. Leave system combinations alone.
        foreach (int key in new[]{8,9,13,32,33,34,35,36,37,38,39,40,45,46,226}) yield return key;
        for (int i=48;i<=57;i++) yield return i;
        for (int i=65;i<=90;i++) yield return i;
        for (int i=96;i<=122;i++) yield return i;
        for (int i=186;i<=192;i++) yield return i;
        for (int i=219;i<=222;i++) yield return i;
    }

    readonly IntPtr host;
    readonly Action<string,bool> notify;
    readonly Timer timer = new Timer {Interval=25};
    readonly List<int> bound = new List<int>();
    readonly Func<IntPtr> foreground;
    readonly Func<IntPtr,bool> allowed;
    readonly Func<string,IntPtr,bool> send;
    IntPtr focus, locked;
    string text;
    bool finishing;
    internal string Value { get { return text; } }
    int position, requested;
    IntPtr queuedEdit;
    bool queued;
    readonly Stopwatch pacing = Stopwatch.StartNew();
    DateTime expires;
    int baseId = 1000;

    internal Output(IntPtr hwnd,Action<string,bool> report)
        : this(hwnd,report,GetForegroundWindow,id => id != hwnd,Send) {}

    internal Output(IntPtr hwnd,Action<string,bool> report,Func<IntPtr> top,
                    Func<IntPtr,bool> allowed,Func<string,IntPtr,bool> write)
    {
        host = hwnd;
        notify = report;
        foreground = top;
        this.allowed = allowed;
        send = write;
        timer.Tick += delegate { Refresh(); Drain(); };
    }

    void Release()
    {
        if (host != IntPtr.Zero)
            foreach (int id in bound) UnregisterHotKey(host,id);
        bound.Clear();
        baseId = baseId >= 46000 ? 1000 : baseId + 256;
    }

    internal void Refresh()
    {
        if (text == null) return;
        if (finishing)
        {
            if (GetAsyncKeyState(0x11)>=0 || foreground()!=focus || DateTime.UtcNow>expires)
                Clear();
            return;
        }
        if (DateTime.UtcNow > expires) { Clear(); notify("Время ввода истекло.",false); return; }
        var active = foreground();
        if (active == focus) return;
        CancelBurst();
        Release();
        focus = active;
        if (active == IntPtr.Zero || (locked != IntPtr.Zero && locked != active) || !allowed(active)) return;
        foreach (var key in KeysForSteps())
        {
            int id = baseId+key;
            if (host == IntPtr.Zero || RegisterHotKey(host,id,0x4002,(uint)key)) bound.Add(id);
        }
        if (bound.Count==0) notify("Не удалось назначить клавиши. Скопируйте текст через меню значка.",true);
        else if (!bound.Contains(Space) || !bound.Contains(baseId + 83))
            notify((bound.Contains(Space) ? "Ctrl+S занят. " : "Ctrl+пробел занят. ") +
                "Для ввода используйте Ctrl+" + ((Keys)(bound[0]-baseId)).ToString() + ".",true);
    }

    internal void Ready(string value, bool test=false)
    {
        Clear();
        if (String.IsNullOrEmpty(value)) return;
        text = value.Replace("\r\n","\n").Replace('\r','\n');
        expires = DateTime.UtcNow.AddMinutes(15);
        if (host != IntPtr.Zero) timer.Start();
        Refresh();
        if (focus==IntPtr.Zero || !allowed(focus) || (bound.Contains(Space) && bound.Contains(baseId+83)))
            notify(test ? "ТЕСТ готов. Нажмите в поле Блокнота и, удерживая Ctrl, нажмите пробел 4 раза."
                        : "Текст готов. В поле ввода удерживайте Ctrl и нажимайте пробел или буквы.",false);
    }

    internal void Press(int id)
    {
        if (text==null || finishing || !bound.Contains(id) || DateTime.UtcNow>expires) return;
        if (foreground()!=focus)
        {
            Refresh();
            return;
        }
        if (requested>=text.Length) return;
        if (!queued && host!=IntPtr.Zero)
            queuedEdit = FocusedEdit(focus);
        requested += StringInfo.GetNextTextElement(text,requested).Length;
        queued=true;
        locked=focus;
        expires=DateTime.UtcNow.AddMinutes(15);
    }

    void CancelBurst()
    {
        requested=position;
        queued=false;
        queuedEdit=IntPtr.Zero;
    }

    internal void Drain()
    {
        if (!queued || text==null || finishing) return;
        if (foreground()!=focus || (host!=IntPtr.Zero && FocusedEdit(focus)!=queuedEdit))
        {
            CancelBurst();
            notify("Поле ввода изменилось. Набор приостановлен.",true);
            return;
        }
        bool native=queuedEdit!=IntPtr.Zero;
        if (!native && host!=IntPtr.Zero && pacing.ElapsedMilliseconds<40) return;
        string next=native ? text.Substring(position,requested-position) : StringInfo.GetNextTextElement(text,position);
        if (!(native ? Insert(queuedEdit,next) : send(next,focus)))
        {
            CancelBurst();
            notify("Символ не отправлен. Отпустите модификаторы и повторите Ctrl+пробел. Текст сохранён.",true);
            return;
        }
        pacing.Restart();
        position += next.Length;
        if (position==requested) CancelBurst();
        expires = DateTime.UtcNow.AddMinutes(15);
        if (position == text.Length)
        {
            // Don't let a final extra S reach the editor before Ctrl is released.
            if (host!=IntPtr.Zero && GetAsyncKeyState(0x11)<0)
            {
                finishing=true;
                expires=DateTime.UtcNow.AddSeconds(10);
            }
            else Clear();
            notify("Готово. Отпустите Ctrl.",false);
        }
    }

    internal void MoveHere()
    {
        if (text==null || finishing) { notify("Нет текста для переноса.",true); return; }
        locked = foreground();
        focus = IntPtr.Zero;
        Release();
        Refresh();
        if (bound.Count>0) notify("Продолжайте ввод в этом окне.",false);
    }

    internal int Space { get { return baseId + 32; } }
    internal void Clear()
    {
        timer.Stop();
        position=0;
        CancelBurst();
        Release();
        focus = locked = IntPtr.Zero;
        text = null;
        finishing = false;
    }
    public void Dispose() { Clear(); timer.Dispose(); }
}
