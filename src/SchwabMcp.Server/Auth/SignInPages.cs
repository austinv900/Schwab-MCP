using System.Text.Encodings.Web;
using SchwabMcp.Server.Options;

namespace SchwabMcp.Server.Auth;

internal static class SignInPages
{
    private static string E(string? text) => HtmlEncoder.Default.Encode(text ?? "");

    public static IResult Form(string sealedRequest, AuthorizationRequest request, ServerOptions options, string? error = null)
    {
        var mayTrade = options.CanTrade && request.Scopes.Contains(Scopes.Trade);
        var serverCap = options.MaxOrderCostUsd is { } cap ? $"This server allows up to ${E(cap.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture))}." : "This server sets no limit.";
        return Page("Connect Schwab", $"""
            <h1>Connect your Schwab account</h1>
            <p><strong>{E(request.ClientName)}</strong> will get access, and you'll return to <strong>{E(ReturnsTo(request.RedirectUri))}</strong>.
            If you didn't start this, close the page.</p>
            {(error is null ? "" : $"<p class=\"error\" role=\"alert\">{E(error)}</p>")}
            <form method="post" action="/oauth/authorize" autocomplete="on">
              <input type="hidden" name="request" value="{E(sealedRequest)}">
              <label>App key <input name="app_key" required maxlength="200" autocomplete="username" spellcheck="false"></label>
              <label>App secret <input name="app_secret" type="password" required maxlength="200" autocomplete="current-password"></label>
              <p class="hint">From your own app at <a href="https://developer.schwab.com" target="_blank" rel="noreferrer">developer.schwab.com</a>. The secret is stored encrypted.</p>
              <fieldset><legend>Callback address registered for your app</legend>
                <label class="inline"><input type="radio" name="callback" value="server" checked> <code>{E(options.CallbackUrl)}</code></label>
                <label class="inline"><input type="radio" name="callback" value="local"> A <code>https://127.0.0.1</code> address:</label>
                <input name="local_callback" value="https://127.0.0.1" maxlength="200" aria-label="Local callback address" spellcheck="false">
              </fieldset>
              <fieldset><legend>Access</legend>
                <label class="inline"><input type="radio" name="access" value="read" checked> Read only</label>
                {(mayTrade ? $"""
                <label class="inline"><input type="radio" name="access" value="trade"> Read and trade. Orders are sent with <strong>no confirmation step</strong>.</label>
                <label>Your limit per order, in dollars (optional) <input name="max_order_cost" inputmode="decimal" maxlength="15"></label>
                <p class="hint">{serverCap}</p>
                """ : "")}
              </fieldset>
              <button>Continue to Schwab</button>
            </form>
            """, error is null ? 200 : 400);
    }

    public static IResult Paste(string pendingId, string schwabUrl, string callback, string? error = null) => Page("Finish connecting", $"""
        <h1>Finish at Schwab</h1>
        {(error is null ? "" : $"<p class=\"error\" role=\"alert\">{E(error)}</p>")}
        <ol>
          <li><a href="{E(schwabUrl)}" target="_blank" rel="noreferrer">Sign in at Schwab</a> and approve access.</li>
          <li>Your browser then opens an address starting with <code>{E(callback)}</code> and shows an error. That is expected.</li>
          <li>Copy the whole address and paste it here straight away. It expires in about 30 seconds.</li>
        </ol>
        <form method="post" action="/oauth/paste">
          <input type="hidden" name="pending" value="{E(pendingId)}">
          <label>Address <input name="url" required maxlength="4000" autocomplete="off" spellcheck="false"></label>
          <button>Connect</button>
        </form>
        """, error is null ? 200 : 400);

    public static IResult Problem(string message, int status = 400) => Page("Sign-in problem", $"<h1>Sign-in problem</h1><p>{E(message)}</p>", status);

    private static string ReturnsTo(string redirect) => new Uri(redirect) switch
    {
        { IsLoopback: true } => "an app on this computer",
        { Scheme: "https" } u => u.Host,
        var u => $"the {u.Scheme} app",
    };

    private static IResult Page(string title, string body, int status) => Results.Content($$"""
        <!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width"><title>{{E(title)}}</title>
        <style>
          :root { color-scheme: light dark; font: 16px/1.5 system-ui, sans-serif }
          body { max-width: 34rem; margin: 2rem auto; padding: 0 1rem }
          label { display: block; margin: 1rem 0 .25rem } label.inline { margin: .5rem 0 }
          input:not([type=radio]) { width: 100%; padding: .5rem; font: inherit; box-sizing: border-box }
          fieldset { margin: 1rem 0; border: 1px solid #8888; border-radius: 6px } button { padding: .6rem 1.2rem; font: inherit }
          .hint { font-size: .875rem; margin: .25rem 0 } .error { border-left: 4px solid #c33; padding-left: .75rem } code { overflow-wrap: anywhere }
        </style></head><body>{{body}}</body></html>
        """, "text/html; charset=utf-8", statusCode: status);
}
