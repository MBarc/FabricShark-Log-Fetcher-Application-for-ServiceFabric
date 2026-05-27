using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Encodings.Web;

namespace LogFetcher
{
    /// <summary>
    /// Server-rendered HTML for FabricShark, in the same style as the sibling
    /// HealthMonitoring dashboard (blue/green palette, cards, fetch-based refresh).
    /// All dynamic text is HTML-encoded via H()/J(); the live event stream is rendered
    /// client-side with textContent so captured log payloads can never inject markup.
    /// </summary>
    public static class WebUi
    {
        public const string ProductName = "FabricShark";
        public const string Tagline = "Service Fabric log tap";

        // Cluster identity shown in every tab title; set once at startup by the listener.
        public static string ClusterName = "";

        // Public URL prefix the app is served under (e.g. "/FabricShark/LogFetcher" behind the SF
        // reverse proxy, or "" at the root). Set once at startup by the listener. Emitted as a
        // <base href> so every relative link/form/fetch below resolves under it regardless of the
        // current route's depth — the one knob that makes the UI prefix-correct behind the proxy.
        public static string PathBase = "";

        // The real Service Fabric orange-hexagon logo (favicon.png, 24x24, transparent background),
        // as served by the local Service Fabric Explorer at :19080. Embedded as a base64 PNG data
        // URI and reused for BOTH the browser-tab favicon and the command-bar brand mark, so the
        // asset ships inline in the HTML with no binary file in the package and no extra route.
        private const string SfLogoDataUri = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAABgAAAAYCAYAAADgdz34AAAACXBIWXMAAA7EAAAOxAGVKw4bAAAB/UlEQVR4XqXSMUhbURTH4Zdr0GJIIaLQLlJSKCG6ZNHVDi2BLAodOhQzBANqu5gOgWRso0JLoLRFKVIKhXYsSLHQQdDFtkIHQbGDkSwp2QNBWtrfg8MbDtz3LviHjyOee8/1XW/Mc8jZg1vXKS9RkMZnPEy//9WJ2htzGD5I+Ymsah0jxyEXYfsNolLQw0VWeuRyB4yH9y5/wFl0z85E3P8kpQlbmrIm+gAWXkUGV2T4PcoBbmIDqzgRq9iQ3oGs9fy9MiMZvCKaceozLCOOHr5iFhdY4qVsWb6wRHmNQXzCHSTwB6/w2D/gCY0adH5jluHfIq5xWoZfg85TQ1m07G2FDheypmVpLxrKiKU5CteMWRojhnJoaf6Aa75bGoeGsoK+anRRh2vq6KpGHxXDHe7TmMIbnEqzxu9brtNlbU0apzJrihl7RhYcoUxjHn7uwjlqz7w/C0ceMdD33kGe5zfkOlnW5tHR/zujPvUfZRtJzMA1M7JnW2YEiUPnC8r4wFecUz/iORv/qr96gFLBfdwI9qoYtWmY0pBeCjmsYxM6m9LLISWNhszQBwSKyECnxMa0J5GfS9DJoBh2RROwpcrgY2lkYctE2AFt2LIAl7TDrugtutDZwZyyA52uzAgSg37TWcoL3EYP71DlFfXUugRlDUUksItHrDuhBvkPjpKgs3+0TEoAAAAASUVORK5CYII=";

        private const string FaviconLink = "<link rel='icon' type='image/png' href='" + SfLogoDataUri + "' />";

        // Command-bar brand mark (top-left). Same orange SF logo; the transparent PNG sits cleanly
        // on the dark command bar.
        private const string LogoImg = "<img class='logo' width='24' height='24' alt='' src='" + SfLogoDataUri + "' />";

        // SFX-style left tree: expand/collapse, plus an Applications branch populated from /api/apps.
        private const string TreeJs = @"
function tgl(el){ el.parentElement.classList.toggle('collapsed'); }
function tleaf(text, muted){
  var d = document.createElement('div'); d.className = 'tree-row leaf' + (muted ? ' muted' : '');
  var sp = document.createElement('span'); sp.className = 'cspc'; d.appendChild(sp);
  var lb = document.createElement('span'); lb.className = 'tlabel'; lb.textContent = text; d.appendChild(lb);
  return d;
}
(function(){
  document.querySelectorAll('.tree-row.leaf[data-path]').forEach(function(a){
    if(location.pathname.endsWith(a.getAttribute('data-path'))) a.classList.add('active');
  });
  var c = document.getElementById('app-tree'); if(!c) return;
  fetch('api/apps',{cache:'no-store'}).then(function(r){ return r.json(); }).then(function(apps){
    c.innerHTML = '';
    if(!apps || !apps.length){ c.appendChild(tleaf('(none)', true)); return; }
    var q = decodeURIComponent(location.search);
    apps.forEach(function(a){
      var link = document.createElement('a'); link.className = 'tree-row leaf';
      link.href = 'capture/new?app=' + encodeURIComponent(a.name);
      var sp = document.createElement('span'); sp.className = 'cspc'; link.appendChild(sp);
      var ic = document.createElement('span'); ic.className = 'tico'; ic.textContent = '▢'; link.appendChild(ic);
      var lb = document.createElement('span'); lb.className = 'tlabel'; lb.textContent = a.shortName; link.appendChild(lb);
      if(a.name && q.indexOf(a.name) >= 0) link.classList.add('active');
      c.appendChild(link);
    });
  }).catch(function(){ c.innerHTML = ''; c.appendChild(tleaf('(unavailable)', true)); });
})();
";

        // HTML-encode arbitrary text for element content / attribute values.
        public static string H(object value) => WebUtility.HtmlEncode(value?.ToString() ?? string.Empty);

        // <base> so every relative link/form/fetch resolves under the public prefix. Always ends in
        // a slash ("/FabricShark/LogFetcher/" or "/"), which is what relative resolution needs.
        private static string BaseTag() => $"<base href='{H((PathBase ?? "").TrimEnd('/') + "/")}'>";

        // Encode for a JavaScript string literal inside an HTML attribute (e.g. onclick).
        public static string J(object value)
            => WebUtility.HtmlEncode(JavaScriptEncoder.Default.Encode(value?.ToString() ?? string.Empty));

        // Encode for a JavaScript string literal inside an inline <script> block.
        public static string JsRaw(object value) => JavaScriptEncoder.Default.Encode(value?.ToString() ?? string.Empty);

        // extraBodyEnd is rendered just before </body> so page scripts run AFTER the DOM exists
        // (scripts in <head> would call getElementById before the elements are parsed).
        public static string Layout(string title, string body, string extraHead = "", string extraBodyEnd = "")
        {
            return $@"<!DOCTYPE html>
<html lang='en'>
<head>
    <meta charset='UTF-8'>
    <meta name='viewport' content='width=device-width, initial-scale=1.0'>
    {BaseTag()}
    <title>{ProductName}{(string.IsNullOrEmpty(ClusterName) ? "" : " | " + H(ClusterName))}</title>
    {FaviconLink}
    <style>{Styles()}</style>
    {extraHead}
</head>
<body>
    <header class='topbar'>
        <div class='brand'>{LogoImg}<span class='brand-name'>{ProductName}</span></div>
        <div class='env'>Service Fabric Diagnostics</div>
    </header>
    <div class='layout'>
        <nav class='sidebar'>
            <div class='tree'>
                <div class='tree-node'>
                    <div class='tree-row twist' onclick='tgl(this)'><span class='chev'>▾</span><span class='tico'>⬡</span><span class='tlabel'>Service Fabric Cluster</span></div>
                    <div class='tree-children'>
                        <a class='tree-row leaf' data-path='/fabricshark-dashboard' href='fabricshark-dashboard'><span class='cspc'></span><span class='tico'>▦</span><span class='tlabel'>Dashboard</span></a>
                        <div class='tree-node'>
                            <div class='tree-row twist' onclick='tgl(this)'><span class='chev'>▾</span><span class='tico'>≣</span><span class='tlabel'>Applications</span></div>
                            <div class='tree-children' id='app-tree'><div class='tree-row leaf muted'><span class='cspc'></span><span class='tlabel'>Loading…</span></div></div>
                        </div>
                    </div>
                </div>
            </div>
        </nav>
        <main class='main'>
            <div class='container'>
                {body}
            </div>
        </main>
    </div>
    <script>{TreeJs}</script>
    {extraBodyEnd}
</body>
</html>";
        }

        public static string Home(string nodeName)
        {
            var cluster = string.IsNullOrEmpty(ClusterName) ? nodeName : ClusterName;
            return Layout("Home", $@"
        <div class='banner'>
            <strong>Diagnostic tool - handle output as confidential.</strong>
            Captured logs may contain secrets; redaction is best-effort, not a guarantee. This service runs
            as <code>LocalSystem</code> and is intended for ad-hoc, time-boxed use during an incident, then removal.
        </div>

        <section class='hero card'>
            <h1 class='hero-title'>Capture a target application's logs</h1>
            <p class='hero-lead'>Pick the application your AppDev team is troubleshooting, choose which nodes to
            tap, then have them reproduce the issue. Events stream in live, merged across nodes, and can be exported.</p>
            <div class='hero-actions'>
                <a class='btn btn-lg' href='apps'>Choose an application →</a>
            </div>
            <p class='hero-meta'>Coordinating from node <strong>{H(nodeName)}</strong> · cluster <strong>{H(cluster)}</strong></p>
        </section>

        <h2 class='section-title'>What you can capture</h2>
        <div class='cap-grid'>
            <div class='cap-card'>
                <div class='cap-ico'>&#8803;</div>
                <h3>Logs (ETW)</h3>
                <p>Live EventSource / ETW stream from the app's own providers - what most SF services emit. A
                PerfView / WPA <code>.etl</code> is recorded alongside for offline analysis.</p>
            </div>
            <div class='cap-card'>
                <div class='cap-ico'>&#9638;</div>
                <h3>Event Log</h3>
                <p>Windows Event Log: the .NET crash sources and Service Fabric runtime errors that surface in
                Event Viewer / SFX but never reach the app's own ETW stream.</p>
            </div>
            <div class='cap-card'>
                <div class='cap-ico'>&#8644;</div>
                <h3>Network</h3>
                <p>Packet headers via pktmon (open in Wireshark as <code>.pcapng</code>), scoped to the app's
                endpoint ports plus its outbound dependency ports.</p>
            </div>
        </div>");
        }

        public static string AppsPage(List<AppInfo> apps, string nodeName)
        {
            string rows;
            if (apps.Count == 0)
            {
                rows = "<div class='no-items'>No applications found, or this service lacks query access to the cluster.</div>";
            }
            else
            {
                rows = string.Join("", apps.Select(a =>
                {
                    var name = a.ApplicationName?.ToString() ?? "";
                    var shortName = name.Replace("fabric:/", "");
                    return $@"
                    <a class='app-row' href='capture/new?app={Uri.EscapeDataString(name)}'>
                        <div class='app-main'>
                            <div class='app-name'>{H(shortName)}</div>
                            <div class='app-meta'>{H(a.TypeName)} v{H(a.TypeVersion)} ·
                                <span class='health {HealthClass(a.HealthState)}'>{H(a.HealthState)}</span></div>
                        </div>
                        <span class='btn'>Select nodes →</span>
                    </a>";
                }));
            }

            return Layout("Applications", $@"
        <div class='card'>
            <h2>Cluster applications</h2>
            <p class='muted'>Node <strong>{H(nodeName)}</strong>. Choose an application to pick which
            nodes to capture from.</p>
            <div class='app-list'>{rows}</div>
        </div>
        <a class='btn-secondary' href='fabricshark-dashboard'>← Back</a>");
        }

        public static string NewCapturePage(Uri app, Dictionary<string, int> placement, Dictionary<string, string> addrs, string nodeName, bool networkEnabled)
        {
            var appStr = app?.ToString() ?? "";
            var shortName = appStr.Replace("fabric:/", "");

            // Prefer the nodes that actually host the app; fall back to all nodes if placement
            // could not be resolved (so the operator can still pick).
            var hostNodes = placement.Keys.OrderByDescending(k => placement[k]).ToList();
            bool fellBack = hostNodes.Count == 0;
            if (fellBack) hostNodes = addrs.Keys.OrderBy(k => k).ToList();

            string checks;
            if (hostNodes.Count == 0)
            {
                checks = "<div class='no-items'>No nodes resolved. Capture will default to the node you are connected to.</div>";
            }
            else
            {
                checks = string.Join("", hostNodes.Select(node =>
                {
                    var here = string.Equals(node, nodeName, StringComparison.OrdinalIgnoreCase);
                    var reachable = here || addrs.ContainsKey(node);
                    var count = placement.TryGetValue(node, out var c) ? c : 0;
                    var meta = fellBack ? "no replica info" : $"{count} replica(s)";
                    var dis = reachable ? "" : "disabled";
                    var note = reachable ? (here ? " (you are here)" : "") : " (no address / node down)";
                    return $@"
                    <label class='node-row {(reachable ? "" : "off")}'>
                        <input type='checkbox' name='node' value='{H(node)}' {(reachable ? "checked" : "")} {dis} />
                        <span class='node-name'>{H(node)}{note}</span>
                        <span class='count'>{H(meta)}</span>
                    </label>";
                }));
            }

            var networkRadio = networkEnabled
                ? "<label><input type='radio' name='type' value='network' onclick='showOpts()' /> Network (packets) - pktmon → Wireshark .pcapng</label>"
                : "";
            var typeChooser = $@"
                <h3>Capture type</h3>
                <div class='type-row'>
                    <label><input type='radio' name='type' value='logs' checked onclick='showOpts()' /> Logs (ETW) - live event stream from the app's own providers</label>
                    <label><input type='radio' name='type' value='evtlog' onclick='showOpts()' /> Event Log - Windows Event Log (.NET crashes &amp; SF runtime errors)</label>
                    {networkRadio}
                </div>";

            return Layout("New capture", $@"
        <div class='card'>
            <h2>Capture · {H(shortName)}</h2>
            {(fellBack ? "<div class='banner'>Replica placement could not be resolved; showing all cluster nodes. Pick the node(s) where the app runs.</div>" : "")}
            <form method='post' action='capture/start'>
                <input type='hidden' name='app' value='{H(appStr)}' />
                {typeChooser}
                <h3>Nodes to capture</h3>
                <div class='node-list'>{checks}</div>

                <div id='opt-logs' class='opt-block'>
                    <div class='lvl'>Levels to capture</div>
                    <div class='level-checks'>
                        <label><input type='checkbox' name='level' value='Critical' checked /> Critical</label>
                        <label><input type='checkbox' name='level' value='Error' checked /> Error</label>
                        <label><input type='checkbox' name='level' value='Warning' checked /> Warning</label>
                        <label><input type='checkbox' name='level' value='Informational' checked /> Information</label>
                        <label><input type='checkbox' name='level' value='Verbose' /> Verbose</label>
                    </div>
                </div>
                <div id='opt-net' class='opt-block' style='display:none'>
                    <div class='banner'>Captures <strong>packet headers only</strong> (no payload bytes), scoped to the
                    app's endpoint ports plus its outbound dependency ports (sampled at start). You'll see connectivity -
                    resets, retransmits, DNS, TLS handshakes - not application content (TLS payloads are encrypted
                    regardless). Open the resulting <code>.pcapng</code> in Wireshark.</div>
                </div>
                <div id='opt-evtlog' class='opt-block' style='display:none'>
                    <div class='banner'>Tails the persisted <strong>Windows Event Log</strong> live into the same view:
                    the <code>Application</code> log (every Error/Critical plus the .NET crash sources - <code>.NET Runtime</code>,
                    <code>Application Error</code>, <code>Windows Error Reporting</code>) and <code>Microsoft-ServiceFabric</code>
                    Admin/Operational (the SF runtime errors behind most SFX health messages). Catches crash/restart errors the
                    app's own ETW stream can't. Application events are best-effort scoped to the target's process name.</div>
                </div>

                <div class='controls' style='margin-top:1rem'>
                    <button class='btn' type='submit'>Start capture</button>
                </div>
            </form>
        </div>
        <a class='btn-secondary' href='apps'>← Applications</a>
        <script>
        function showOpts(){{
            var sel = document.querySelector(""input[name='type']:checked"");
            var v = sel ? sel.value : 'logs';
            document.getElementById('opt-logs').style.display = (v==='logs'||v==='evtlog')?'block':'none';
            var net = document.getElementById('opt-net'); if(net) net.style.display = v==='network'?'block':'none';
            document.getElementById('opt-evtlog').style.display = v==='evtlog'?'block':'none';
        }}
        showOpts();
        </script>");
        }

        public static string CapturePage(Guid group, Uri app, List<string> nodes, string nodeName, int autoStopSeconds, string level, string type, bool etl)
        {
            var appStr = app?.ToString() ?? "";
            var shortName = appStr.Replace("fabric:/", "");
            var groupHex = group.ToString("N");
            var nodesCsv = string.Join(",", nodes);
            var nodesEsc = Uri.EscapeDataString(nodesCsv);
            var appEsc = Uri.EscapeDataString(appStr);
            var nodesJson = "[" + string.Join(",", nodes.Select(n => "'" + JsRaw(n) + "'")) + "]";
            // Hidden <input name='node'> per node so the "Start capture" button can re-run the
            // same capture (new group) once this one is stopped.
            var nodeInputs = string.Join("", nodes.Select(n => $"<input type='hidden' name='node' value='{H(n)}' />"));

            var js = LiveJs
                .Replace("__GROUP__", groupHex)
                .Replace("__NODES_JSON__", nodesJson)
                .Replace("__NODES_PARAM__", nodesEsc)
                .Replace("__AUTOSTOP__", autoStopSeconds.ToString())
                .Replace("__ETL__", etl ? "true" : "false");
            var etlVal = etl ? "true" : "false";

            var body = $@"
        <div class='card'>
            <div class='capture-head'>
                <h2>Capture · {H(shortName)}</h2>
                <span id='state' class='state'>starting…</span>
            </div>
            <div class='stat-grid'>
                <div><div class='stat-label'>Captured (all nodes)</div><div class='stat-val' id='captured'>0</div></div>
                <div><div class='stat-label'>Dropped (buffer full)</div><div class='stat-val' id='dropped'>0</div></div>
                <div><div class='stat-label'>Nodes</div><div class='stat-val'>{nodes.Count}</div></div>
                <div><div class='stat-label'>Auto-stop in</div><div class='stat-val' id='autostop'>-</div></div>
            </div>
            <div class='controls'>
                <button class='btn-secondary' id='pausebtn' type='button' onclick='togglePause()'>⏸ Pause view</button>
                <form id='stopform' method='post' action='capture/stop' style='display:inline'>
                    <input type='hidden' name='group' value='{groupHex}' />
                    <input type='hidden' name='app' value='{H(appStr)}' />
                    <input type='hidden' name='nodes' value='{H(nodesCsv)}' />
                    <input type='hidden' name='level' value='{H(level)}' />
                    <input type='hidden' name='type' value='{H(type)}' />
                    <input type='hidden' name='etl' value='{etlVal}' />
                    <button class='btn-danger' type='submit'>■ Stop capture (all nodes)</button>
                </form>
                <form id='startform' method='post' action='capture/start' style='display:none'>
                    <input type='hidden' name='app' value='{H(appStr)}' />
                    <input type='hidden' name='level' value='{H(level)}' />
                    <input type='hidden' name='type' value='{H(type)}' />
                    <input type='hidden' name='etl' value='{etlVal}' />
                    {nodeInputs}
                    <button class='btn' type='submit'>▶ Start capture</button>
                </form>
                <a class='btn-secondary' href='capture/export?group={groupHex}&amp;app={appEsc}&amp;nodes={nodesEsc}&amp;format=txt'>⬇ .txt</a>
                <a class='btn-secondary' href='capture/export?group={groupHex}&amp;app={appEsc}&amp;nodes={nodesEsc}&amp;format=json'>⬇ .json</a>
                <a class='btn-secondary' href='capture/export?group={groupHex}&amp;app={appEsc}&amp;nodes={nodesEsc}&amp;format=csv'>⬇ .csv</a>
                <button class='btn-secondary' type='button' onclick='clearView()'>Clear view</button>
            </div>
        </div>

        <div class='card'>
            <h3>Per-node status</h3>
            <div id='nodes' class='placement'></div>
        </div>

        <div class='card'>
            <h3>Live events (merged by time)</h3>
            <div class='filterbar'>
                <label>Provider
                    <select id='fProvider'><option value=''>All</option></select>
                </label>
                <label>Level
                    <select id='fLevel'>
                        <option value='0'>All</option>
                        <option value='4'>Info &amp; up</option>
                        <option value='3'>Warning &amp; up</option>
                        <option value='2'>Error &amp; up</option>
                    </select>
                </label>
                <input id='fText' type='text' placeholder='filter text - message / provider / event / node' />
                <span id='matchinfo' class='muted'></span>
            </div>
            <table class='events'>
                <thead><tr><th>Time (UTC)</th><th>Node</th><th>Level</th><th>Provider / Event</th><th>PID</th><th>Message</th></tr></thead>
                <tbody id='rows'></tbody>
            </table>
            <div id='empty' class='no-items'>Waiting for events… have the AppDev team reproduce the issue now.</div>
        </div>
        <a class='btn-secondary' href='apps'>← Applications</a>";

            return Layout("Capture", body, extraBodyEnd: $"<script>{js}</script>");
        }

        public static string NetCapturePage(Guid group, Uri app, List<string> nodes, string nodeName, int autoStopSeconds)
        {
            var appStr = app?.ToString() ?? "";
            var shortName = appStr.Replace("fabric:/", "");
            var groupHex = group.ToString("N");
            var nodesCsv = string.Join(",", nodes);
            var nodesEsc = Uri.EscapeDataString(nodesCsv);
            var nodeInputs = string.Join("", nodes.Select(n => $"<input type='hidden' name='node' value='{H(n)}' />"));

            var js = NetJs
                .Replace("__GROUP__", groupHex)
                .Replace("__NODES_PARAM__", nodesEsc)
                .Replace("__AUTOSTOP__", autoStopSeconds.ToString());

            var body = $@"
        <div class='card'>
            <div class='capture-head'>
                <h2>Network capture · {H(shortName)}</h2>
                <span id='state' class='state'>starting…</span>
            </div>
            <div class='banner'>Packet capture via <code>pktmon</code>, headers only. Most SF traffic is
            TLS-encrypted, so you see connectivity (resets, retransmits, DNS, TLS handshakes), not payloads.
            Stop the capture, then download each node's file and open it in Wireshark.
            <code>.pcapng</code> needs Server 2022 / Win10 2004+; older hosts produce <code>.etl</code> (convert with etl2pcapng).</div>
            <div class='stat-grid'>
                <div><div class='stat-label'>Packets (all nodes)</div><div class='stat-val' id='packets'>-</div></div>
                <div><div class='stat-label'>Throughput</div><div class='stat-val' id='rate'>-</div></div>
                <div><div class='stat-label'>Nodes</div><div class='stat-val'>{nodes.Count}</div></div>
                <div><div class='stat-label'>Auto-stop in</div><div class='stat-val' id='autostop'>-</div></div>
            </div>
            <div class='controls'>
                <form id='stopform' method='post' action='netcapture/stop' style='display:inline'>
                    <input type='hidden' name='group' value='{groupHex}' />
                    <input type='hidden' name='app' value='{H(appStr)}' />
                    <input type='hidden' name='nodes' value='{H(nodesCsv)}' />
                    <button class='btn-danger' type='submit'>■ Stop capture (all nodes)</button>
                </form>
                <form id='startform' method='post' action='capture/start' style='display:none'>
                    <input type='hidden' name='app' value='{H(appStr)}' />
                    <input type='hidden' name='type' value='network' />
                    {nodeInputs}
                    <button class='btn' type='submit'>▶ Start capture</button>
                </form>
                <span class='muted'>Downloads enable once a node's capture is stopped.</span>
            </div>
        </div>

        <div class='card'>
            <h3>Per-node capture</h3>
            <div id='nodes' class='placement'></div>
        </div>
        <a class='btn-secondary' href='apps'>← Applications</a>";

            return Layout("Network capture", body, extraBodyEnd: $"<script>{js}</script>");
        }

        public static string EtlCapturePage(Guid group, Uri app, List<string> nodes, string nodeName, int autoStopSeconds)
        {
            var appStr = app?.ToString() ?? "";
            var shortName = appStr.Replace("fabric:/", "");
            var groupHex = group.ToString("N");
            var nodesCsv = string.Join(",", nodes);
            var nodesEsc = Uri.EscapeDataString(nodesCsv);
            var nodeInputs = string.Join("", nodes.Select(n => $"<input type='hidden' name='node' value='{H(n)}' />"));

            var js = EtlJs
                .Replace("__GROUP__", groupHex)
                .Replace("__NODES_PARAM__", nodesEsc)
                .Replace("__AUTOSTOP__", autoStopSeconds.ToString());

            var body = $@"
        <div class='card'>
            <div class='capture-head'>
                <h2>ETL recording · {H(shortName)}</h2>
                <span id='state' class='state'>starting…</span>
            </div>
            <div class='banner'>Recording the app's ETW providers to a circular <code>.etl</code> per node. No live view -
            stop, then download each node's <code>.etl</code> and open it in PerfView or WPA. The file is scoped to the
            provider set your app uses; filter by process inside the analyzer for exact scoping.</div>
            <div class='stat-grid'>
                <div><div class='stat-label'>Recorded size (all nodes)</div><div class='stat-val' id='size'>0 B</div></div>
                <div><div class='stat-label'>Nodes</div><div class='stat-val'>{nodes.Count}</div></div>
                <div><div class='stat-label'>Auto-stop in</div><div class='stat-val' id='autostop'>-</div></div>
            </div>
            <div class='controls'>
                <form id='stopform' method='post' action='etlcapture/stop' style='display:inline'>
                    <input type='hidden' name='group' value='{groupHex}' />
                    <input type='hidden' name='app' value='{H(appStr)}' />
                    <input type='hidden' name='nodes' value='{H(nodesCsv)}' />
                    <button class='btn-danger' type='submit'>■ Stop recording (all nodes)</button>
                </form>
                <form id='startform' method='post' action='capture/start' style='display:none'>
                    <input type='hidden' name='app' value='{H(appStr)}' />
                    <input type='hidden' name='type' value='etl' />
                    {nodeInputs}
                    <button class='btn' type='submit'>▶ Start recording</button>
                </form>
                <span class='muted'>Downloads enable once a node's recording is stopped.</span>
            </div>
        </div>

        <div class='card'>
            <h3>Per-node recording</h3>
            <div id='nodes' class='placement'></div>
        </div>
        <a class='btn-secondary' href='apps'>← Applications</a>";

            return Layout("ETL recording", body, extraBodyEnd: $"<script>{js}</script>");
        }

        public static string ErrorPage(string title, string safeDetail)
        {
            return Layout("Error", $@"
        <div class='card'>
            <h2>{H(title)}</h2>
            <div class='banner err'>{H(safeDetail)}</div>
            <a class='btn-secondary' href='fabricshark-dashboard'>← Home</a>
        </div>");
        }

        private static string HealthClass(System.Fabric.Health.HealthState h) => h switch
        {
            System.Fabric.Health.HealthState.Ok => "ok",
            System.Fabric.Health.HealthState.Warning => "warn",
            System.Fabric.Health.HealthState.Error => "err",
            _ => "unknown",
        };

        // ---- live polling script (no interpolation; placeholders are substituted) ----
        private const string LiveJs = @"
const GROUP = '__GROUP__';
const NODES = __NODES_JSON__;
const NODES_PARAM = '__NODES_PARAM__';
const AUTOSTOP = parseInt('__AUTOSTOP__', 10);
const ETL = __ETL__;  // true when this live view also has a .etl recording to offer for download
const KEEP = 8000;   // events retained client-side for display-filtering
const SHOW = 2500;   // max rows rendered

let cursors = {}, paused = false, started = Date.now(), running = false;
let all = [];                 // every received event (capped at KEEP)
const providers = new Set();

function togglePause(){
  paused = !paused;
  document.getElementById('pausebtn').textContent = paused ? '> Resume view' : 'Pause view';
  if(!paused) renderAll();
}
function clearView(){ all = []; document.getElementById('rows').innerHTML=''; document.getElementById('empty').style.display='block'; updateInfo(0); }
function levelClass(n){ return n<=2?'lvl-err':(n===3?'lvl-warn':(n===4?'lvl-info':'lvl-verbose')); }
function cursorStr(){ return Object.keys(cursors).map(k => k + ':' + cursors[k]).join(','); }

// ---- display filters (do not affect what is captured server-side) ----
function filters(){
  return {
    prov: document.getElementById('fProvider').value,
    lvl: parseInt(document.getElementById('fLevel').value, 10),
    txt: document.getElementById('fText').value.trim().toLowerCase(),
  };
}
function passes(e, f){
  if(f.prov && e.ProviderName !== f.prov) return false;
  if(f.lvl && !(e.Level <= f.lvl)) return false;   // ETW: lower number = more severe
  if(f.txt){
    const hay = (e.Message+' '+e.ProviderName+' '+(e.EventName||'')+' '+(e.Node||'')).toLowerCase();
    if(hay.indexOf(f.txt) < 0) return false;
  }
  return true;
}
function rowFor(e){
  const tr = document.createElement('tr'); tr.className = levelClass(e.Level);
  const cells = [e.TimeStampUtc.replace('T',' ').replace('Z',''), e.Node||'', e.LevelName,
                 e.ProviderName + (e.EventName?(' / '+e.EventName):''), e.ProcessId, e.Message];
  for(const c of cells){ const td=document.createElement('td'); td.textContent = c; tr.appendChild(td); }
  return tr;
}
function updateInfo(shown){ document.getElementById('matchinfo').textContent = shown + ' shown / ' + all.length + ' captured'; }

function renderAll(){
  const f = filters();
  const tb = document.getElementById('rows'); tb.innerHTML='';
  const matched = all.filter(e => passes(e, f));
  const slice = matched.slice(-SHOW);
  for(const e of slice) tb.appendChild(rowFor(e));
  document.getElementById('empty').style.display = all.length ? 'none' : 'block';
  updateInfo(matched.length);
}

function refreshProviders(){
  const sel = document.getElementById('fProvider'); const cur = sel.value;
  const have = new Set(Array.from(sel.options).map(o => o.value));
  Array.from(providers).sort().forEach(p => {
    if(!have.has(p)){ const o=document.createElement('option'); o.value=p; o.textContent=p; sel.appendChild(o); }
  });
  sel.value = cur;
}

let debounce;
function onFilterChange(){ clearTimeout(debounce); debounce = setTimeout(renderAll, 150); }

async function poll(){
  try{
    const url = 'capture/events?group='+GROUP+'&nodes='+NODES_PARAM+'&cursor='+encodeURIComponent(cursorStr());
    const res = await fetch(url, {cache:'no-store'});
    if(res.ok){
      const data = await res.json();
      running = data.state === 'Running';
      document.getElementById('state').textContent = data.state;
      const sf=document.getElementById('stopform'); if(sf) sf.style.display = running?'inline':'none';
      const stf=document.getElementById('startform'); if(stf) stf.style.display = running?'none':'inline';
      let cap=0, drop=0;
      const nb = document.getElementById('nodes'); nb.innerHTML='';
      for(const p of (data.perNode||[])){
        cap += (p.captured||0); drop += (p.dropped||0);
        const row = document.createElement('div'); row.className = 'place-row' + (p.self?' here':'');
        const left = document.createElement('span');
        left.textContent = p.node + (p.self?' (you are here)':'') + '  [' + p.state + (p.reachable?'':' / unreachable') + ']'
                         + (p.targets ? ('  ' + p.targets + ' proc(s)') : '');
        const right = document.createElement('span'); right.className='count';
        if(ETL && p.state==='Stopped'){
          const a=document.createElement('a'); a.className='btn-secondary'; a.style.margin='0';
          a.href='etlcapture/download?group='+GROUP+'&node='+encodeURIComponent(p.node);
          a.textContent='download .etl';
          right.appendChild(a);
        } else {
          right.textContent = (p.captured||0) + ' events' + ((p.dropped||0)?(', '+p.dropped+' dropped'):'');
        }
        row.appendChild(left); row.appendChild(right); nb.appendChild(row);
      }
      document.getElementById('captured').textContent = cap;
      document.getElementById('dropped').textContent = drop;
      if(data.events && data.events.length){
        const f = filters();
        const tb = document.getElementById('rows');
        let newProvider = false;
        for(const e of data.events){
          all.push(e);
          if(!providers.has(e.ProviderName)){ providers.add(e.ProviderName); newProvider = true; }
          if(e.Node) cursors[e.Node] = Math.max(cursors[e.Node]||0, e.Seq);
          if(!paused && passes(e, f)){
            document.getElementById('empty').style.display='none';
            tb.appendChild(rowFor(e));
          }
        }
        if(all.length > KEEP) all.splice(0, all.length - KEEP);
        while(tb.childElementCount > SHOW){ tb.removeChild(tb.firstChild); }
        if(newProvider) refreshProviders();
        if(!paused) updateInfo(document.getElementById('rows').childElementCount);
      }
    }
  }catch(_){ /* transient; next tick retries */ }
  const remaining = Math.max(0, AUTOSTOP - Math.floor((Date.now()-started)/1000));
  document.getElementById('autostop').textContent = running ? (remaining+'s') : 'stopped';
}

document.getElementById('fProvider').onchange = renderAll;
document.getElementById('fLevel').onchange = renderAll;
document.getElementById('fText').oninput = onFilterChange;
setInterval(poll, 1500);
poll();
";

        // ---- network capture status poller ----
        private const string NetJs = @"
const GROUP = '__GROUP__';
const NODES_PARAM = '__NODES_PARAM__';
let lastPackets = 0, lastT = Date.now(), haveLast = false;

function fmtBytes(n){ if(n<1024) return n+' B'; if(n<1048576) return (n/1024).toFixed(1)+' KB'; return (n/1048576).toFixed(1)+' MB'; }
function fmtNum(n){ return (n||0).toLocaleString(); }

async function poll(){
  try{
    const res = await fetch('netcapture/status?group='+GROUP+'&nodes='+NODES_PARAM, {cache:'no-store'});
    if(res.ok){
      const data = await res.json();
      const running = data.state === 'Running';
      document.getElementById('state').textContent = data.state;
      const sf=document.getElementById('stopform'); if(sf) sf.style.display = running?'inline':'none';
      const stf=document.getElementById('startform'); if(stf) stf.style.display = running?'none':'inline';
      let totalPkts = 0, knownPkts = false, maxAuto = 0;
      const nb = document.getElementById('nodes'); nb.innerHTML='';
      for(const p of (data.perNode||[])){
        if(p.packets >= 0){ totalPkts += p.packets; knownPkts = true; }
        if(p.autoStopInSec > maxAuto) maxAuto = p.autoStopInSec;
        const row = document.createElement('div'); row.className = 'place-row' + (p.self?' here':'');
        const left = document.createElement('span');
        let txt = p.node + (p.self?' (you are here)':'') + '  [' + p.state + (p.reachable?'':' / unreachable') + ']';
        if(p.fault) txt += ' - ' + p.fault;
        else if(p.state==='Running'){
          txt += '  headers-only, ' + (p.filterPorts||0) + ' port filter(s)';
          if(p.packets >= 0) txt += ', ' + fmtNum(p.packets) + ' pkts';
          txt += ', ' + (p.elapsedSec||0) + 's';
        }
        left.textContent = txt;
        const right = document.createElement('span'); right.className='count';
        if(p.state==='Stopped' && (p.fileBytes||0) > 0){
          const a = document.createElement('a'); a.className='btn-secondary'; a.style.margin='0';
          a.href = 'netcapture/download?group='+GROUP+'&node='+encodeURIComponent(p.node);
          a.textContent = 'download ' + (p.pcapngReady?'.pcapng':'.etl') + ' (' + fmtBytes(p.fileBytes) + ')';
          right.appendChild(a);
        } else if(p.packets >= 0){
          right.textContent = fmtNum(p.packets) + ' pkts';
        }
        row.appendChild(left); row.appendChild(right); nb.appendChild(row);
      }
      document.getElementById('packets').textContent = knownPkts ? fmtNum(totalPkts) : '-';
      const now = Date.now();
      if(running && knownPkts && haveLast){
        const dt = (now - lastT) / 1000;
        const pps = dt > 0 ? Math.max(0, (totalPkts - lastPackets) / dt) : 0;
        document.getElementById('rate').textContent = pps.toFixed(0) + ' pkt/s';
      } else if(!running){
        document.getElementById('rate').textContent = '-';
      }
      lastPackets = totalPkts; lastT = now; haveLast = knownPkts;
      // Auto-stop is driven by the server's state now (not a page-load timer), so pressing
      // Stop shows 'stopped' instead of appearing to reset a countdown.
      document.getElementById('autostop').textContent = running ? (maxAuto + 's') : 'stopped';
    }
  }catch(_){ }
}
setInterval(poll, 2000);
poll();
";

        // ---- .etl recording status poller ----
        private const string EtlJs = @"
const GROUP = '__GROUP__';
const NODES_PARAM = '__NODES_PARAM__';
const AUTOSTOP = parseInt('__AUTOSTOP__', 10);
let started = Date.now(), running = false;

function fmtBytes(n){ if(n<1024) return n+' B'; if(n<1048576) return (n/1024).toFixed(1)+' KB'; return (n/1048576).toFixed(1)+' MB'; }

async function poll(){
  try{
    const res = await fetch('etlcapture/status?group='+GROUP+'&nodes='+NODES_PARAM, {cache:'no-store'});
    if(res.ok){
      const data = await res.json();
      running = data.state === 'Running';
      document.getElementById('state').textContent = data.state;
      const sf=document.getElementById('stopform'); if(sf) sf.style.display = running?'inline':'none';
      const stf=document.getElementById('startform'); if(stf) stf.style.display = running?'none':'inline';
      let total = 0;
      const nb = document.getElementById('nodes'); nb.innerHTML='';
      for(const p of (data.perNode||[])){
        total += (p.fileBytes||0);
        const row = document.createElement('div'); row.className = 'place-row' + (p.self?' here':'');
        const left = document.createElement('span');
        let txt = p.node + (p.self?' (you are here)':'') + '  [' + p.state + (p.reachable?'':' / unreachable') + ']';
        if(p.fault) txt += ' - ' + p.fault;
        else if(p.detail) txt += '  ' + p.detail;
        left.textContent = txt;
        const right = document.createElement('span'); right.className='count';
        if(p.state==='Stopped' && (p.fileBytes||0) > 0){
          const a = document.createElement('a'); a.className='btn-secondary'; a.style.margin='0';
          a.href = 'etlcapture/download?group='+GROUP+'&node='+encodeURIComponent(p.node);
          a.textContent = 'download .' + (p.ext||'etl') + ' (' + fmtBytes(p.fileBytes) + ')';
          right.appendChild(a);
        } else {
          right.textContent = fmtBytes(p.fileBytes||0);
        }
        row.appendChild(left); row.appendChild(right); nb.appendChild(row);
      }
      document.getElementById('size').textContent = fmtBytes(total);
    }
  }catch(_){ }
  const remaining = Math.max(0, AUTOSTOP - Math.floor((Date.now()-started)/1000));
  document.getElementById('autostop').textContent = running ? (remaining+'s') : 'stopped';
}
setInterval(poll, 2000);
poll();
";

        // Service Fabric Explorer (dark) design language - palette taken from SFX's own theme
        // variables (#191919 header, #262626 canvas, #0075c9 accent, light-weight large titles).
        private static string Styles() => @"
:root{
  --accent-bg:#191919;--canvas:#262626;--panel:#2d2d2d;
  --line:#3a3a3a;--line2:#4c4c4c;
  --blue:#0075c9;--blue-light:#70daf8;--blue-hover:#1a86d8;
  --text:#fff;--text2:#d4d4d4;--text3:#c9c9c9;--muted:#9d9b9b;
  --ok:#3fb950;--warn:#e3b341;--err:#f85149;
  --radius:5px;--shadow:rgba(0,0,0,.24) 0 3px 8px;
}
*{margin:0;padding:0;box-sizing:border-box}
html,body{height:100%}
body{font-family:'Segoe UI',-apple-system,'Helvetica Neue','Lucida Grande',Trebuchet,Arial,sans-serif;color:var(--text2);background:var(--canvas);line-height:1.42857;font-size:10pt}
/* Form controls don't inherit font-family by default; SFX (Bootstrap) resets them. Without this,
   buttons/selects/inputs render in the browser's default UI font instead of Segoe UI. */
button,input,select,textarea{font-family:inherit;font-size:inherit;line-height:inherit}

/* SFX dark command bar */
.topbar{height:48px;background:var(--accent-bg);display:flex;align-items:center;justify-content:space-between;padding:0 16px;position:sticky;top:0;z-index:20;border-bottom:1px solid var(--line2)}
.topbar .brand{display:flex;align-items:center;gap:8px}
.topbar .logo{display:block}
.brand-name{font-size:16px;font-weight:600;letter-spacing:.2px;color:#fff}
.topbar .env{font-size:12px;color:var(--text2)}

/* left nav + content */
.layout{display:flex;min-height:calc(100vh - 48px)}
.sidebar{width:240px;flex:0 0 240px;background:var(--accent-bg);border-right:1px solid var(--line2);padding:6px 0;overflow-x:hidden}
.tree{font-size:13px}
.tree-row{display:flex;align-items:center;gap:6px;padding:5px 10px;color:var(--text3);text-decoration:none;cursor:pointer;border-left:3px solid transparent;white-space:nowrap}
.tree-row:hover{background:#222;color:#fff}
.tree-row.active{background:#222;border-left-color:var(--blue);color:#fff}
.tree-children .tree-row{padding-left:26px}
.tree-children .tree-children .tree-row{padding-left:44px}
.tree-node.collapsed>.tree-children{display:none}
.chev{display:inline-block;width:10px;font-size:9px;color:var(--muted);transition:transform .12s}
.tree-node.collapsed>.tree-row .chev{transform:rotate(-90deg)}
.cspc{display:inline-block;width:10px}
.tico{color:var(--muted);font-size:12px;width:16px;text-align:center}
.tlabel{overflow:hidden;text-overflow:ellipsis}
.tree-row.active .tico{color:var(--blue-light)}
.tree-row.muted,.tree-row.muted:hover{color:var(--muted);background:none;cursor:default}
.main{flex:1;min-width:0;background:var(--canvas)}
.container{max-width:1200px;margin:0 auto;padding:20px 24px}

/* panels */
.card{background:var(--panel);border:1px solid var(--line);border-radius:var(--radius);padding:16px 20px;margin-bottom:16px;box-shadow:var(--shadow)}
.card h2{font-size:22px;font-weight:300;color:#fff;margin-bottom:8px}
.card h3{font-size:14px;font-weight:600;color:#fff;margin-bottom:8px}
.muted{color:var(--muted);font-size:12px}

/* dashboard landing */
.hero{padding:20px 22px}
.hero-title{font-size:26px;font-weight:300;color:#fff;letter-spacing:.2px;margin-bottom:12px}
.hero-lead{color:var(--text2);font-size:14px;line-height:1.6;max-width:680px;margin-bottom:18px}
.hero-actions{margin-bottom:14px}
.hero-meta{color:var(--muted);font-size:12px;margin:0}
.btn-lg{padding:9px 20px;font-size:14px}
.section-title{font-size:12px;font-weight:600;text-transform:uppercase;letter-spacing:.7px;color:var(--text3);margin:22px 0 12px}
.cap-grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(250px,1fr));gap:16px}
.cap-card{background:var(--panel);border:1px solid var(--line);border-radius:var(--radius);padding:18px 20px;box-shadow:var(--shadow)}
.cap-card .cap-ico{width:36px;height:36px;border-radius:6px;background:rgba(0,117,201,.14);color:var(--blue-light);display:flex;align-items:center;justify-content:center;font-size:18px;margin-bottom:12px}
.cap-card h3{font-size:14px;font-weight:600;color:#fff;margin-bottom:6px}
.cap-card p{color:var(--text2);font-size:12.5px;line-height:1.55}

/* messages */
.banner{background:rgba(227,179,65,.12);border:1px solid rgba(227,179,65,.3);border-left:4px solid var(--warn);color:#e8d9a8;padding:10px 14px;border-radius:var(--radius);margin-bottom:14px;font-size:12.5px}
.banner.err{background:rgba(248,81,73,.12);border-color:rgba(248,81,73,.3);border-left-color:var(--err);color:#f5b5b1}

/* buttons */
.btn{display:inline-block;background:var(--blue);color:#fff;border:1px solid var(--blue);border-radius:var(--radius);padding:6px 16px;font-size:13px;font-weight:600;cursor:pointer;text-decoration:none}
.btn:hover{background:var(--blue-hover);border-color:var(--blue-hover)}
.btn-secondary{display:inline-block;background:transparent;color:var(--text2);border:1px solid var(--line2);border-radius:var(--radius);padding:5px 14px;font-size:13px;font-weight:600;cursor:pointer;text-decoration:none;margin-right:6px}
.btn-secondary:hover{background:#333;border-color:#6a6a6a;color:#fff}
.btn-danger{background:var(--err);color:#fff;border:1px solid var(--err);border-radius:var(--radius);padding:5px 14px;font-size:13px;font-weight:600;cursor:pointer}
.btn-danger:hover{background:#e03b32;border-color:#e03b32}

/* application list */
.app-list{display:flex;flex-direction:column;margin-top:8px}
.app-row{display:flex;align-items:center;gap:12px;padding:12px 8px;border-bottom:1px solid var(--line);text-decoration:none;color:inherit}
.app-row:hover{background:#333}
.app-main{flex:1}.app-name{font-weight:600;color:var(--blue-light);font-size:14px}.app-meta{font-size:12px;color:var(--muted)}

/* node selection */
.node-list{display:flex;flex-direction:column;gap:4px;margin-top:6px}
.node-row{display:flex;align-items:center;gap:10px;padding:8px 10px;border:1px solid var(--line2);border-radius:var(--radius);cursor:pointer;background:#262626}
.node-row:hover{background:#333}
.node-row.off{opacity:.5}
.node-row .node-name{flex:1;font-weight:500;color:var(--text2)}
.node-row .count{color:var(--muted);font-size:12px}
.lvl{font-size:12px;color:var(--muted)}.lvl select{display:block;margin-top:4px;padding:4px 6px;background:#1f1f1f;color:#fff;border:1px solid var(--line2);border-radius:var(--radius)}
.level-checks{display:flex;flex-wrap:wrap;gap:6px 18px;margin-top:6px}
.level-checks label{display:flex;align-items:center;gap:6px;color:var(--text2);font-size:13px;font-weight:400;cursor:pointer}
.level-checks input{cursor:pointer;margin:0}
.type-row{display:flex;flex-direction:column;gap:8px;margin:8px 0 14px}
.type-row label{cursor:pointer;display:flex;align-items:center;gap:8px;color:var(--text2)}
.opt-block{margin-top:6px}

/* health / status */
.health{padding:2px 8px;border-radius:var(--radius);font-size:11.5px;font-weight:600}
.health.ok{background:rgba(63,185,80,.16);color:var(--ok)}
.health.warn{background:rgba(227,179,65,.16);color:var(--warn)}
.health.err{background:rgba(248,81,73,.16);color:var(--err)}
.health.unknown{background:#333;color:var(--muted)}
.capture-head{display:flex;justify-content:space-between;align-items:center}
.state{padding:3px 10px;border-radius:var(--radius);background:rgba(0,117,201,.25);color:var(--blue-light);font-weight:600;font-size:12px}

/* metric tiles */
.stat-grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(150px,1fr));gap:1px;background:var(--line2);border:1px solid var(--line2);border-radius:var(--radius);overflow:hidden;margin:12px 0}
.stat-grid>div{background:var(--panel);padding:12px 16px}
.stat-label{font-size:11.5px;color:var(--muted)}.stat-val{font-size:22px;font-weight:300;color:#fff;margin-top:2px}
.controls{display:flex;gap:8px;flex-wrap:wrap;align-items:center;margin-top:4px}

.placement .place-row{display:flex;justify-content:space-between;padding:8px 10px;border-bottom:1px solid var(--line);font-size:12.5px}
.place-row.here{background:#333;font-weight:600;color:#fff}
.place-row .count{color:var(--muted)}

/* event list */
table.events{width:100%;border-collapse:collapse;font-size:12px;font-family:'Cascadia Mono',Consolas,'Courier New',monospace}
table.events th{text-align:left;background:#1f1f1f;color:var(--text2);font-weight:600;padding:6px 8px;border-bottom:1px solid var(--line2);position:sticky;top:48px}
table.events td{padding:5px 8px;border-bottom:1px solid var(--line);vertical-align:top;white-space:pre-wrap;word-break:break-word;color:var(--text3)}
tr.lvl-err{background:rgba(248,81,73,.08)}tr.lvl-warn{background:rgba(227,179,65,.08)}
tr.lvl-err td:nth-child(3){color:var(--err);font-weight:700}tr.lvl-warn td:nth-child(3){color:var(--warn);font-weight:700}
tr.lvl-verbose{color:var(--muted)}

.filterbar{display:flex;gap:12px;align-items:center;flex-wrap:wrap;margin-bottom:10px}
.filterbar label{font-size:12px;color:var(--muted)}
.filterbar select,.filterbar input{padding:4px 6px;font-size:12.5px;background:#1f1f1f;color:#fff;border:1px solid var(--line2);border-radius:var(--radius)}
.filterbar input{flex:1;min-width:240px}
.filterbar input::placeholder{color:var(--muted)}
.no-items{padding:20px;text-align:center;color:var(--muted);font-style:italic}
code{background:#1f1f1f;padding:1px 4px;border-radius:3px;font-family:Consolas,monospace;font-size:12px;color:var(--blue-light)}

@media (max-width:760px){.sidebar{display:none}.container{padding:14px}}
";
    }
}
