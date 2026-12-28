using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed class Tray : Form
{
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hwnd, int id, uint mod, uint key);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hwnd, int id);

    readonly TextBox key = new TextBox {UseSystemPasswordChar = true}, model = new TextBox();
    readonly CheckBox retry = new CheckBox { Text = "Один повтор при коротком отказе" };
    readonly TextBox editor = new TextBox {Multiline = true, AcceptsReturn = true, AcceptsTab = true,
        ScrollBars = ScrollBars.Vertical, MaxLength = 40000};
    readonly Label message = new Label {ForeColor = Color.Firebrick};
    readonly NotifyIcon icon = new NotifyIcon {Icon = SystemIcons.Application, Text = "JSI"};
    readonly ToolStripMenuItem shortcuts = new ToolStripMenuItem("Сочетания клавиш");
    readonly ToolStripMenuItem reset = new ToolStripMenuItem("Сбросить ответ");
    readonly List<int> registered = new List<int>();
    readonly HttpClient client;
    readonly Settings cfg;
    readonly Output output;
    CancellationTokenSource pending;
    bool running;
    string status = "JSI";
    string secret;

    T Put<T>(T c, int x, int y, int w, int h) where T : Control
    {
        c.SetBounds(x,y,w,h);
        Controls.Add(c);
        return c;
    }

    void LabelAt(string text, int x, int y, int width)
    {
        Put(new Label { Text = text, AutoSize = false }, x,y,width,25);
    }

    internal Tray(HttpClient http)
    {
        client = http;
        Text = "JSI  •  Настройки";
        BackColor = Color.White;
        Font = new Font("Segoe UI", 10);
        ForeColor = Color.FromArgb(25,40,62);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        StartPosition = FormStartPosition.CenterScreen;
        MaximizeBox = false;
        AutoScaleMode = AutoScaleMode.None;
        ClientSize = new Size(672,590);
        try { cfg = Settings.Load(Settings.FileName); }
        catch { cfg = new Settings(); message.Text = "Не удалось открыть настройки. Используются исходные значения."; }
        model.Text = cfg.Model;
        editor.Text = cfg.Prompt;
        retry.Checked = cfg.RetryOnNonAnswer;
        LabelAt("Ключ OpenAI API",22,18,400);
        LabelAt("Модель",453,18,190);
        Put(key,24,46,410,28);
        Put(model,455,46,193,28);
        LabelAt("Ключ хранится в памяти до выхода из программы.",22,81,620);
        LabelAt("Инструкция для модели (необязательно)",22,128,345);
        Put(retry,370,124,278,30);
        Put(editor,24,160,624,187);
        LabelAt("Если оставить поле пустым, в OpenAI отправится только снимок.",22,355,632);
        LabelAt("Снимок охватывает весь монитор под указателем. Каждый запрос платный.",22,389,632);
        LabelAt("Ctrl+Alt+F8 — снимок, Ctrl+Alt+F9 — сброс, Ctrl+Alt+F10 — перенос.",22,413,632);
        LabelAt("При конфликте клавиши изменятся. Проверьте их в меню значка в трее.",22,441,632);
        LabelAt(Output.Hint,22,465,632);
        Put(message,22,495,630,28);
        var apply = Put(new Button { Text = "Сохранить и свернуть в трей", ForeColor = Color.White,
            BackColor = Color.FromArgb(0,108,99), FlatStyle = FlatStyle.Flat }, 351,530,297,40);
        apply.FlatAppearance.BorderSize = 0;
        apply.Click += delegate { Start(false); };
        Put(new Button {Text = "Проверить ввод"},153,530,185,40).Click += delegate { Start(true); };
        Put(new Button {Text = "Выход"},24,530,120,40).Click += delegate { Close(); };

        var menu = new ContextMenuStrip();
        var state = new ToolStripMenuItem { Enabled = false };
        menu.Items.Add(state);
        menu.Opening += delegate { state.Text = status; };
        menu.Items.Add("Проверить ввод без API",null,delegate { TestTyping(); });
        menu.Items.Add("Скопировать текст целиком",null,delegate {
            if (output.Value==null) { SetStatus("Дождитесь ответа.",true); return; }
            try { Clipboard.SetText(output.Value.Replace("\n",Environment.NewLine)); Clear(false);
                  SetStatus("Текст скопирован. Теперь можно нажать Ctrl+V.",false); }
            catch (Exception) { SetStatus("Буфер обмена занят. Повторите копирование.",true); }
        });
        menu.Items.Add(shortcuts);
        menu.Items.Add("Настройки", null, delegate { Edit(); });

        reset.Click += delegate { Clear(true); };
        menu.Items.Add(reset);
        menu.Items.Add("Выход",null,delegate { Close(); });
        icon.ContextMenuStrip = menu;
        icon.DoubleClick += delegate { Edit(); };
        output = new Output(Handle,SetStatus);
    }

    bool Bind(int id, Keys k, uint modifiers)
    {
        if (!RegisterHotKey(Handle, id, 0x4000u | modifiers, (uint)k)) return false;
        registered.Add(id);
        return true;
    }

    internal static string Choose(int id, Keys key, Func<int,Keys,uint,bool> bind)
    {
        if (bind(id,key,3)) return "Ctrl+Alt+" + key;
        if (bind(id,key,7)) return "Ctrl+Alt+Shift+" + key;
        if (bind(id,key,6)) return "Ctrl+Shift+" + key;
        return null;
    }

    internal string RegisterControls()
    {
        string capture = Choose(10,Keys.F8,Bind);
        string cancel = Choose(11,Keys.F9,Bind);
        string move = Choose(12,Keys.F10,Bind);
        shortcuts.DropDownItems.Clear();
        shortcuts.DropDownItems.Add("Снимок — " + (capture ?? "нет свободных клавиш")).Enabled = false;
        shortcuts.DropDownItems.Add("Сброс — " + (cancel ?? "через меню")).Enabled = false;
        shortcuts.DropDownItems.Add("Перенос — " + (move ?? "нет свободных клавиш")).Enabled = false;
        reset.ShortcutKeyDisplayString = cancel ?? "";

        return "Снимок — " + (capture ?? "недоступен") + ". Сброс — " + (cancel ?? "через меню") +
            ". Перенос — " + (move ?? "недоступен") + ".";
    }

    void Unbind()
    {
        foreach (int id in registered) UnregisterHotKey(Handle, id);
        registered.Clear();
    }

    void Start(bool test)
    {
        cfg.Prompt = editor.Text.Trim();
        cfg.Model = model.Text.Trim();
        cfg.RetryOnNonAnswer = retry.Checked;
        secret = key.Text.Trim();
        if (cfg.Model.Length == 0)
        { message.Text = "Укажите модель."; return; }
        if (!test && secret.Length == 0)
        { message.Text = "Введите ключ OpenAI API. Для проверки ввода он не нужен."; return; }
        try { cfg.Save(Settings.FileName); }
        catch { message.Text = "Не удалось сохранить настройки. Проверьте права на папку."; return; }
        string assigned = RegisterControls();
        running = true;
        message.Text = "";
        Hide();
        icon.Visible = true;
        if (test) TestTyping();
        else SetStatus(assigned,!registered.Contains(10));
    }

    internal void TestTyping()
    {
        Clear(false);
        output.Ready("ТЕСТ",true);
    }

    void SetStatus(string msg, bool error)
    {
        if (IsDisposed || !running) return;
        status = error ? "Ошибка • " + msg : msg;
    }

    void Edit()
    {
        running = false;
        Unbind();
        Clear(false);
        icon.Visible = false;
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    void Clear(bool announce)
    {
        var old = pending;
        pending = null;
        if (old != null) old.Cancel();
        output.Clear();
        if (announce) SetStatus("Ввод и запрос сброшены.",false);
    }

    protected override void WndProc(ref Message m)
    {
        if (running && m.Msg == 0x312)
        {
            int id = m.WParam.ToInt32();
            if (id == 10) BeginRequest();
            else if (id == 11) Clear(true);
            else if (id == 12) output.MoveHere();

            else output.Press(id);
            return;
        }
        base.WndProc(ref m);
    }

    static Bitmap ScreenImage()
    {
        var rect = Screen.FromPoint(Cursor.Position).Bounds;
        var bmp = new Bitmap(rect.Width,rect.Height,System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        try {
            using (var g = Graphics.FromImage(bmp))
                g.CopyFromScreen(rect.Location,Point.Empty,rect.Size);
            return bmp;
        }
        catch { bmp.Dispose(); throw; }
    }

    async void BeginRequest()
    {
        await Request(ScreenImage);
    }

    internal async Task Request(Func<Bitmap> capture)
    {
        if (pending != null) { SetStatus("Запрос ещё выполняется.",false); return; }
        if (secret.Length == 0) { SetStatus("Введите ключ API в настройках.",true); return; }
        output.Clear();
        string prompt=cfg.Prompt, selectedModel=cfg.Model;
        bool retryEnabled=cfg.RetryOnNonAnswer;
        using (var request = new CancellationTokenSource())
        {
            pending = request;
            try
            {
                string body;
                using (var image = capture())
                {
                    SetStatus(selectedModel+"  •  Жду ответа OpenAI.",false);
                    body = await Task.Run(() => Api.MakeBody(image,selectedModel,prompt),request.Token);
                }
                if (pending != request) return;
                var text = await Api.AskForTray(client,secret,body,request.Token,retryEnabled);
                if (pending == request) output.Ready(text);
            }
            catch (Exception ex)
            {
                if (pending == request)
                    SetStatus(ex is OperationCanceledException ? "Истекло время ожидания." :
                        ex is HttpRequestException ? "Ошибка соединения с OpenAI." :
                        ex is InvalidDataException || ex is InvalidOperationException ? ex.Message :
                        "Ошибка при создании снимка или обработке ответа.",true);
            }
            finally { if (pending == request) pending = null; }
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        running = false;
        Unbind();
        Clear(false);
        output.Dispose();
        icon.Visible = false;
        icon.ContextMenuStrip.Dispose();
        icon.Dispose();
        base.OnFormClosed(e);
    }

    [STAThread]
    static void Main()
    {
        bool created;
        using (var instance = new Mutex(true,@"Local\JSITray-v1",out created))
        {
            if (!created) return;
            SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            using (var client = new HttpClient(new HttpClientHandler {AllowAutoRedirect=false}))
            using (var window = new Tray(client)) Application.Run(window);
        }
    }
}
