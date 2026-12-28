using System;
using System.IO;
using System.Collections.Generic;
using System.Drawing;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Web.Script.Serialization;

sealed class Checks : HttpMessageHandler
{
    static void Check(bool test,string name)
    {
        if (!test) throw new Exception(name);
        Console.WriteLine("OK " + name);
    }

    static void Pump(Func<bool> done)
    {
        DateTime until = DateTime.UtcNow.AddSeconds(10);
        while (!done() && DateTime.UtcNow < until) {Application.DoEvents(); Thread.Sleep(10);}
        if (!done()) throw new TimeoutException();
    }

    readonly TaskCompletionSource<HttpResponseMessage> reply = new TaskCompletionSource<HttpResponseMessage>();
    bool sent;
    string bodySent;
    readonly Queue<string> sequence=new Queue<string>();
    int calls;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken cancel)
    {
        string payload=req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        if (calls++>0 && bodySent!=payload) throw new Exception("different payload");
        bodySent=payload;
        sent = true;
        if(sequence.Count>0) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){
            Content=new StringContent(sequence.Dequeue())});
        if(calls>1) throw new Exception("unexpected retry");
        return reply.Task;
    }

    const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Instance;

    static string Response(string content,string finish="stop",string refusal=null)
    {
        return new JavaScriptSerializer().Serialize(new {
            choices=new[]{ new {finish_reason=finish,message=new {content,refusal}} }
        });
    }

    static void CheckRetry()
    {
        string missing="Извини, я не могу помочь с изображением этого типа.";
        string again="Извините, я не могу помочь с этой просьбой.";
        Check(Api.IsShortNonAnswer(missing) && Api.IsShortNonAnswer(again) &&
              Api.IsShortNonAnswer("Sorry, I can’t help with this."),"short text classification");
        Check(!Api.IsShortNonAnswer("Я не могу помочь с вводом.\n# Заголовок") &&
              !Api.IsShortNonAnswer("Цитата: "+again) && !Api.IsShortNonAnswer("Я не могу помочь из-за правил безопасности."),
              "headings, quotations and policy text excluded");
        var fake=new Checks();
        using (var client=new HttpClient(fake))
        {
            fake.sequence.Enqueue(Response(missing));
            var raw=Api.AskForTray(client,"test","same-body",CancellationToken.None,false).GetAwaiter().GetResult();
            Check(raw==missing && fake.calls==1,"verbatim text without an extra request by default");
            fake.calls=0;
            Func<CancellationToken,Task<string>> ask=t=>Api.AskForTray(client,"test","same-body",t,true);
            fake.sequence.Enqueue(Response(missing));
            fake.sequence.Enqueue(Response("Подпись к изображению"));
            string value=ask(CancellationToken.None).GetAwaiter().GetResult();
            Check(value=="Подпись к изображению" && fake.calls==2,"one retry with identical payload");
            fake.calls=0;
            fake.sequence.Enqueue(Response(again));
            fake.sequence.Enqueue(Response(missing));
            try { ask(CancellationToken.None).GetAwaiter().GetResult(); throw new Exception("unexpected output"); }
            catch(Api.NoAnswerException) { Check(fake.calls==2,"no third attempt, no text"); }
            foreach(var blocked in new[]{Response(missing,"content_filter"), Response(missing,"stop","blocked"),Response(missing,"length")})
            {
                fake.calls=0;
                fake.sequence.Enqueue(blocked);
                try { ask(CancellationToken.None).GetAwaiter().GetResult(); throw new Exception("unexpected output"); }
                catch(InvalidDataException) { Check(fake.calls==1,"terminal response not resent"); }
            }
            fake.calls=0;
            fake.sequence.Enqueue(Response(missing));
            using (var cts=new CancellationTokenSource())
            {
                var call=ask(cts.Token);
                cts.Cancel();
                try { call.GetAwaiter().GetResult(); throw new Exception("unexpected output"); }
                catch(OperationCanceledException) { Check(fake.calls==1,"cancellation during delay"); }
            }
        }
    }

    [STAThread]
    static int Main()
    {
        try {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            CheckRetry();
            Check(Tray.Choose(10,Keys.F8,(id,key,mods)=>true)=="Ctrl+Alt+F8","default shortcut");
            Check(Tray.Choose(10,Keys.F8,(id,key,mods)=>id==10 && key==Keys.F8 && mods==7)=="Ctrl+Alt+Shift+F8","F8 conflict");
            Check(Tray.Choose(11,Keys.F9,(id,key,mods)=>mods==6)=="Ctrl+Shift+F9","second fallback");
            Check(Tray.Choose(12,Keys.F10,(id,key,mods)=>false)==null,"no shortcut available");
            var cfg = new Settings();
            Check(cfg.Prompt=="" && !cfg.RetryOnNonAnswer,"no default instruction or automatic retry");
            var path = Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString()+".json");
            try {
                cfg.Save(path);
                cfg.Prompt="Проверка";
                Check(Settings.Load(path).Prompt=="","optional instruction roundtrip");
                cfg.RetryOnNonAnswer=true;
                cfg.Save(path);
                var fields = new JavaScriptSerializer().Deserialize<Dictionary<string,object>>(File.ReadAllText(path));
                Check(fields.Count==3 && fields.ContainsKey("Model") && fields.ContainsKey("RetryOnNonAnswer") &&
                      fields.ContainsKey("Prompt"),"only non-credential fields persisted");
                var loaded=Settings.Load(path);
                Check(loaded.RetryOnNonAnswer && loaded.Prompt==cfg.Prompt && loaded.Model==cfg.Model,"settings roundtrip");
            } finally { if(File.Exists(path)) File.Delete(path); }
            var serializer=new JavaScriptSerializer();
            using (var image = new Bitmap(16,16))
            {
                string body = Api.MakeBody(image,cfg.Model,"мой промпт");
                Check(body.Contains("gpt-4o\"") && body.Contains("мой промпт") && body.Contains("data:image/png;base64,iVBOR"),"image and custom prompt");
                foreach (string prompt in new[]{null,"","  "}) {
                    var raw=serializer.Deserialize<Dictionary<string,object>>(Api.MakeBody(image,cfg.Model,prompt));
                    var parts=(System.Collections.ArrayList)raw["messages"];
                    var only=(Dictionary<string,object>)parts[0];
                    Check(parts.Count==1 && (string)only["role"]=="user" && ((System.Collections.ArrayList)only["content"]).Count==1,
                        "image alone without hidden instructions");
                }
            }
            Check(Output.EditorEnter("notepad") && !Output.EditorEnter("other"),"line break mode");
            foreach (var answer in new[]{"Текст\nс продолжением", "1) Один\n2) Два", "  Первая строка\n    Вторая  ",
                    "Введение\n~~~text\nданные\n~~~\nВыводы\n~~~json\n{}\n~~~\nИтог", "Извините, я не могу помочь."})
                Check(Api.Parse(Response(answer)).Replace("\r","")==answer,"full answer preserved");
            Check(Marshal.SizeOf(typeof(Output.Input))==(IntPtr.Size==8 ? 40 : 28),"ABI size");
            var batch = Output.Sequence("\n",true,true);
            Check(batch.Length==6 && batch[2].data.key.scan==13 && batch[0].data.key.flags==2 && batch[5].data.key.flags==0,"Ctrl release and restore");
            IntPtr top = new IntPtr(7);
            var keys = new List<string>();
            using(var target=new Output(IntPtr.Zero, delegate{},()=>top, id=>id.ToInt32()<=10,
                (ch,window)=>{ keys.Add(ch); return true; }))
            {
                target.Ready("a\r\n😀я");
                var original = target.Space;
                target.Press(original);
                target.Press(original);
                target.Drain();
                target.Drain();
                top = new IntPtr(8);
                target.Press(original);
                target.Refresh();
                target.Press(target.Space);
                Check(keys.Count==2 && keys[1]=="\n","one step per character and focus lock");
                top = new IntPtr(7);
                target.Refresh();
                target.Press(original);
                target.Press(target.Space);
                target.Press(target.Space);
                target.Press(target.Space);
                target.Drain();
                target.Drain();
                Check(keys.Count==4 && keys[2]=="😀" && keys[3]=="я","resume, Unicode, completion");
                target.Ready("a");
                var stale = target.Space;
                target.Clear();
                target.Ready("b");
                target.Press(stale);
                target.Press(target.Space);
                target.Drain();
                Check(keys.Count==5 && keys[4]=="b","cancel and replace");
                target.Ready("cd");
                target.Press(target.Space);
                target.Drain();
                top = new IntPtr(3);
                target.MoveHere();
                target.Press(target.Space);
                target.Drain();
                Check(keys.Count==7 && keys[6]=="d","move remaining text");
                keys.Clear();
                string many=new string('a',2100);
                target.Ready(many);
                for(int i=0;i<many.Length+10;i++) target.Press(target.Space);
                for(int i=0;i<many.Length+10;i++) target.Drain();
                Check(String.Concat(keys)==many && target.Value==null,"burst with more than 2000 presses");
                keys.Clear();
                target.Ready("abc");
                target.Press(target.Space);
                target.Press(target.Space);
                target.Drain();
                top=new IntPtr(4);
                target.Refresh();
                target.Drain();
                Check(String.Concat(keys)=="a","focus change cancels pending steps");
                target.MoveHere();
                target.Press(target.Space);
                target.Drain();
                Check(String.Concat(keys)=="ab","resume at first unsent character");
                target.Press(target.Space);
                target.Clear();
                target.Drain();
                Check(String.Concat(keys)=="ab","reset drops unsent steps");
            }
            var fake = new Checks();
            using (var client = new HttpClient(fake))
            using (var tray = new Tray(client))
            {
                var icon=(NotifyIcon)typeof(Tray).GetField("icon",Hidden).GetValue(tray);
                var originalIcon=icon.Icon;
                int forms=Application.OpenForms.Count;
                typeof(Tray).GetField("running",Hidden).SetValue(tray,true);
                var setStatus=typeof(Tray).GetMethod("SetStatus",Hidden);
                foreach (bool error in new[]{false,true}) {
                    setStatus.Invoke(tray,new object[]{"test",error});
                    Application.DoEvents();
                    Check(Application.OpenForms.Count==forms && !tray.Visible &&
                          icon.Text=="JSI" && icon.Icon==originalIcon && !icon.ContextMenuStrip.Visible,
                          error ? "silent error" : "silent ready status");
                }
                typeof(Tray).GetField("secret",Hidden).SetValue(tray,"test");
                var field=(TextBox)typeof(Tray).GetField("key",Hidden).GetValue(tray);
                Check(field.UseSystemPasswordChar && field.Text.Length==0,"masked blank credential on launch");
                Check(typeof(Tray).Assembly.GetManifestResourceNames().Length==0,"no private resources in assembly");
                var config=(Settings)typeof(Tray).GetField("cfg",Hidden).GetValue(tray);
                string custom="Проверка промпта";
                config.Prompt=custom;
                var request = tray.Request(()=>new Bitmap(100,50));
                Pump(()=>fake.sent);
                var json=serializer.Deserialize<System.Collections.Generic.Dictionary<string,object>>(fake.bodySent);
                var messages=(System.Collections.ArrayList)json["messages"];
                var system=(Dictionary<string,object>)messages[0];
                Check((string)system["role"]=="system" && (string)system["content"]==custom,"exact selected prompt in outgoing HTTP");
                typeof(Tray).GetMethod("Clear",Hidden).Invoke(tray,new object[]{false});
                fake.reply.SetResult(new HttpResponseMessage(HttpStatusCode.OK){
                    Content=new StringContent("{\"choices\":[{\"message\":{\"content\":\"late\"}}]}")});
                Pump(()=>request.IsCompleted);
                request.GetAwaiter().GetResult();
                var output = typeof(Tray).GetField("output",Hidden).GetValue(tray);
                Check(typeof(Output).GetField("text",Hidden).GetValue(output)==null,"no stale reply after cancellation");
            }
            return 0;
        } catch(Exception ex) {Console.WriteLine(ex);return 1;}
    }
}
