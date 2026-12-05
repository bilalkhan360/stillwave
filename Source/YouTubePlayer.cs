using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Stillwave
{
    internal sealed class YouTubePlayer : IDisposable
    {
        private const string PlayerUrl = "https://com.stillwave.app/player";
        private readonly Grid host;
        private readonly WebView2 view;
        private readonly string document;
        private Task initialization;
        private string currentPage;
        private int sequence;
        private bool disposed;

        internal event Action<string> MessageReceived;

        internal YouTubePlayer(Grid host)
        {
            this.host = host;
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Stillwave.YouTubePlayer.html"))
            using (var reader = new StreamReader(stream))
                document = reader.ReadToEnd();
            view = new WebView2 { DefaultBackgroundColor = System.Drawing.Color.Black };
            host.Children.Add(view);
        }

        internal async Task LoadAsync(string id, double volume, Func<bool> mayStart)
        {
            await (initialization ?? (initialization = InitializeAsync()));
            if (disposed || !mayStart())
                return;
            currentPage = PlayerUrl + "?v=" + id + "&session=" + ++sequence +
                "&volume=" + (int)Math.Round(volume * 100);
            view.CoreWebView2.Navigate(currentPage);
        }

        private async Task InitializeAsync()
        {
            string folder = Path.Combine(LibraryStore.DirectoryPath, "WebView2");
            var environment = await CoreWebView2Environment.CreateAsync(null, folder);
            if (disposed)
                return;
            await view.EnsureCoreWebView2Async(environment);
            if (disposed)
                return;

            var core = view.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultScriptDialogsEnabled = false;
            core.Settings.AreHostObjectsAllowed = false;
            core.AddWebResourceRequestedFilter(PlayerUrl + "*", CoreWebView2WebResourceContext.Document,
                CoreWebView2WebResourceRequestSourceKinds.Document);
            core.WebResourceRequested += (sender, args) =>
            {
                if (args.Request.Uri == currentPage)
                    args.Response = environment.CreateWebResourceResponse(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(document)),
                        200, "OK", "Content-Type: text/html; charset=utf-8\r\nReferrer-Policy: strict-origin-when-cross-origin\r\nCache-Control: no-store");
                else
                    args.Response = environment.CreateWebResourceResponse(null, 404, "Not Found", "");
            };
            core.NavigationStarting += (sender, args) =>
            {
                if (args.Uri != currentPage && args.Uri != "about:blank")
                    args.Cancel = true;
            };
            core.NavigationCompleted += (sender, args) =>
            {
                if (!args.IsSuccess && args.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled &&
                    currentPage != null && core.Source == currentPage)
                    Publish("error:network");
            };
            core.NewWindowRequested += (sender, args) =>
            {
                args.Handled = true;
                Uri link;
                if (Uri.TryCreate(args.Uri, UriKind.Absolute, out link) && link.Scheme == Uri.UriSchemeHttps &&
                    (link.Host == "www.youtube.com" || link.Host == "youtube.com") && args.IsUserInitiated)
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(link.AbsoluteUri) { UseShellExecute = true });
            };
            core.WebMessageReceived += (sender, args) =>
            {
                if (currentPage != null && args.Source == currentPage)
                    Publish(args.TryGetWebMessageAsString());
            };
        }

        internal async void Command(string javascript)
        {
            if (disposed || currentPage == null || view.CoreWebView2 == null)
                return;
            try { await view.CoreWebView2.ExecuteScriptAsync(javascript); }
            catch (InvalidOperationException) { }
            catch (System.Runtime.InteropServices.COMException) { }
        }

        internal void Reset()
        {
            currentPage = null;
            if (!disposed && view.CoreWebView2 != null)
                view.CoreWebView2.Navigate("about:blank");
        }

        private void Publish(string text)
        {
            var handler = MessageReceived;
            if (handler != null)
                handler(text);
        }

        public void Dispose()
        {
            disposed = true;
            view.Dispose();
            host.Children.Remove(view);
        }
    }
}
