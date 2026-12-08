using System.Windows;
using System.Windows.Threading;
using System.Diagnostics;
using Ddc;
namespace WindowsChecks;
static class Program
{
    static void Check(bool condition,string message){if(!condition)throw new Exception(message);Console.WriteLine("PASS "+message);}
    [STAThread]static int Main()
    {
        var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};int result=1;
        app.Dispatcher.BeginInvoke(async ()=>{
            try{await Exercise();result=0;}catch(Exception e){Console.Error.WriteLine(e);}finally{app.Shutdown();}
        });
        app.Run();return result;
    }
    static async Task Until(Func<bool> test){
        var sw=Stopwatch.StartNew();while(!test()){if(sw.Elapsed>TotalTimeout)throw new TimeoutException("Expected browser state did not arrive.");await Task.Delay(100);}
    }
    static readonly TimeSpan TotalTimeout=TimeSpan.FromSeconds(90);
    static async Task Exercise()
    {
        var owner=new Window{Width=800,Height=600};var grid=new System.Windows.Controls.Primitives.UniformGrid{Columns=3,Rows=3};owner.Content=grid;owner.Show();
        var session=new BrowserSession(owner);var tiles=new List<BrowserTile>();
        try{
            for(int i=0;i<9;i++){
                var model=new Panel{Home=i,Slot=i,Name=$"Fixture {i}",StartupUrl=$"http://127.0.0.1:8765/?panel={i}",Zoom=i==0?.75:i==1?1.25:1};
                var t=new BrowserTile(model,session,()=>{},()=>{},(_,_)=>{});tiles.Add(t);grid.Children.Add(t.Surface);
            }
            await Task.WhenAll(tiles.Select(t=>t.Start()));await Until(()=>tiles.All(t=>t.State=="Loaded"));
            Check(tiles.Select(t=>t.Core).Distinct().Count()==9,"nine independently navigated WebViews");
            var a=tiles[0];var b=tiles[1];var width=b.Surface.ActualWidth;var stamp=await b.Core!.ExecuteScriptAsync("window.instance");
            var bView=(Microsoft.Web.WebView2.Wpf.WebView2)b.Surface.Children[^1];
            Check(Math.Abs(bView.ZoomFactor-1.25)<.001,"independent zoom");
            await a.Core!.CallDevToolsProtocolMethodAsync("Runtime.evaluate","{\"expression\":\"document.documentElement.requestFullscreen()\",\"userGesture\":true}");
            await Until(()=>a.WebsiteFullscreen);
            Check(!b.WebsiteFullscreen && b.Surface.ActualWidth==width,"HTML fullscreen is contained");
            await a.ExitWebsite();await Until(()=>!a.WebsiteFullscreen);
            a.Go("http://127.0.0.1:8765/?panel=updated");await Until(()=>a.State=="Loaded" && a.Core.Source.EndsWith("updated"));
            Check(await b.Core.ExecuteScriptAsync("window.instance")==stamp,"neighbor retains its document");
            Check(!a.Core.Settings.IsWebMessageEnabled && !a.Core.Settings.AreHostObjectsAllowed,"page bridge disabled");
            var displays=Displays.Read();Check(displays.Count>0,"Windows display enumeration");
            Console.WriteLine("Unique display targets: "+displays.Count(d=>d.Unique));
        }finally{foreach(var t in tiles)t.Dispose();owner.Close();}
    }
}
