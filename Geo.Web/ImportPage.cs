namespace TransLog.Geo;

/// <summary>The /import page: status, and buttons that need the admin key.</summary>
public static class ImportPage
{
    public const string Html = """
        <!DOCTYPE html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <meta name="robots" content="noindex">
        <title>TransLog Geo – import</title>
        <style>
          body{font:16px system-ui,sans-serif;max-width:640px;margin:0 auto;padding:16px;color:#0B1F3A;background:#f6f7f9}
          h1{font-size:20px;margin:0 0 12px} h1 span{color:#F97316}
          input{width:100%;padding:10px;border:1px solid #c5cad1;border-radius:8px;font-size:16px;box-sizing:border-box}
          .row{display:flex;gap:8px;flex-wrap:wrap;margin-top:10px}
          button{flex:1 1 45%;padding:11px;border:0;border-radius:8px;background:#0B1F3A;color:#fff;font-size:15px}
          button.warn{background:#b42318} button:disabled{opacity:.5}
          .card{background:#fff;border:1px solid #dfe3e8;border-radius:10px;padding:12px;margin-top:14px}
          .bar{height:10px;background:#e3e7ee;border-radius:99px;overflow:hidden;margin:8px 0}
          .bar div{height:100%;background:#F97316;width:0}
          dl{display:grid;grid-template-columns:auto 1fr;gap:4px 12px;margin:0} dt{color:#555} dd{margin:0;word-break:break-word}
          #note{margin-top:10px;font-size:14px} small{color:#666}
        </style>
        </head>
        <body>
        <h1>Trans<span>Log</span> Geo – import</h1>
        <label for="key">Admin key</label>
        <input id="key" type="password" autocomplete="off" autocapitalize="off">
        <div class="row">
          <button data-a="check">Check for new data</button>
          <button data-a="start">Import now</button>
          <button data-a="github">Ask GitHub for new data</button>
          <button data-a="cancel" class="warn">Cancel import</button>
        </div>
        <div id="note"></div>
        <div class="card">
          <label for="pt">Try a point</label>
          <input id="pt" value="-22.894700,30.530412" placeholder="lat,lon or a Google Maps link" autocapitalize="off" autocorrect="off">
          <div class="row"><button data-a="try">Look up address</button></div>
          <dl id="res" style="margin-top:10px"></dl>
        </div>
        <div class="card">
          <dl id="data"></dl>
        </div>
        <div class="card" id="jobCard" hidden>
          <strong id="jobTitle"></strong>
          <div class="bar"><div id="bar"></div></div>
          <dl id="job"></dl>
        </div>
        <p><small>Data © OpenStreetMap contributors, ODbL 1.0. Keep this page open during an import: it keeps the site awake.</small></p>
        <script>
        const $ = id => document.getElementById(id);
        function dl(el, pairs){
          el.replaceChildren();
          for (const [k, v] of pairs){
            if (v === null || v === undefined || v === '') continue;
            const dt = document.createElement('dt'); dt.textContent = k;
            const dd = document.createElement('dd'); dd.textContent = v;
            el.append(dt, dd);
          }
        }
        const when = s => s ? new Date(s.endsWith('Z') ? s : s + 'Z').toLocaleString('en-ZA') : '';
        const n = x => (x ?? 0).toLocaleString('en-ZA');
        async function refresh(){
          try{
            const r = await fetch('/status', {cache:'no-store', headers:{'X-Admin-Key': $('key').value}});
            const s = await r.json();
            if (s.ok === false){ $('note').textContent = s.error || ('HTTP ' + r.status); return; }
            dl($('data'), [['Data date', s.dataDate || 'none yet'], ['Region', s.region], ['Roads', n(s.roads)], ['Places', n(s.places)],
              ['Points of interest', n(s.pois)], ['Areas', n(s.areas)], ['Imported', when(s.importedAt)], ['Last check', when(s.lastCheckAt)], ['Check said', s.lastCheckNote],
              ['Asked GitHub', when(s.lastDispatchAt)]]);
            const j = s.job;
            $('jobCard').hidden = !j;
            if (j){
              $('jobTitle').textContent = `Import #${j.id}: ${j.status}`;
              const pct = j.status === 'Done' ? 100 : (j.stageTotal ? Math.min(100, 100 * j.rowsDone / j.stageTotal) : 0);
              $('bar').style.width = pct.toFixed(1) + '%';
              dl($('job'), [['Stage', j.stage], ['Rows', j.stageTotal ? `${n(j.rowsDone)} of ${n(j.stageTotal)}` : n(j.rowsDone)],
                ['Skipped', j.skipped ? n(j.skipped) : ''], ['Why', j.reason], ['Started', when(j.createdAt)], ['Last step', when(j.updatedAt)],
                ['Finished', when(j.finishedAt)], ['Tries', j.attempts ? j.attempts : ''], ['Error', j.error]]);
            }
          }catch(e){ $('note').textContent = 'Could not read /status: ' + e.message; }
        }
        document.querySelectorAll('button[data-a]').forEach(b => b.addEventListener('click', async () => {
          const a = b.dataset.a;
          if (a === 'cancel' && !b.dataset.sure){ b.dataset.sure = '1'; b.textContent = 'Tap again to cancel'; return; }
          delete b.dataset.sure; if (a === 'cancel') b.textContent = 'Cancel import';
          let url = '/import/' + a;
          if (a === 'try'){
            const m = $('pt').value.match(/(-?\d+(?:\.\d+)?)\s*[,;\s]\s*(-?\d+(?:\.\d+)?)/);
            if (!m){ $('note').textContent = 'Type the point as lat,lon.'; return; }
            url += '?lat=' + m[1] + '&lon=' + m[2];
          }
          b.disabled = true; $('note').textContent = '…';
          try{
            const r = await fetch(url, {method:'POST', headers:{'X-Admin-Key': $('key').value}});
            const j = await r.json().catch(() => ({note: 'HTTP ' + r.status}));
            $('note').textContent = j.note || ('HTTP ' + r.status);
            if (a === 'try'){
              const x = j.result;
              dl($('res'), x ? [['Address', x.address], ['Road', x.road ? `${x.road} (${x.roadType}, ${x.roadMetres} m away)` : 'none within 1 km'],
                ['Place', x.place ? `${x.place}, ${x.placeKm} km` : ''], ['Municipality', x.municipality], ['District', x.district], ['Province', x.province],
                ['Approximate', x.approximate ? 'yes' : 'no'], ['Data date', x.dataDate]] : []);
            }
          }catch(e){ $('note').textContent = e.message; }
          b.disabled = false; refresh();
        }));
        refresh(); setInterval(refresh, 5000);
        </script>
        </body>
        </html>
        """;
}
