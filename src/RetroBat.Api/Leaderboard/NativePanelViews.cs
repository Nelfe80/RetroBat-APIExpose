using System.Globalization;
using RetroBat.Api.Infrastructure;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using static RetroBat.Api.Leaderboard.LeaderboardOverlayService;

namespace RetroBat.Api.Leaderboard;

internal sealed record NativePanelKeys(string Accept = "a", string Back = "b", string X = "x", string Y = "y",
    string PageUp = "l", string PageDown = "r")
{
    public string Glyph(string button) => button switch
    {
        "up" or "down" => "dpad_updown", "left" or "right" => "dpad_leftright",
        "accept" => Accept, "back" => Back, "x" => X, "y" => Y, "pageup" => PageUp, "pagedown" => PageDown,
        _ => button
    };
}

internal sealed record NativePanelView(string Id, string Title, string Rom, string FocusId, object View, object Actions)
{
    internal int WidthPercent { get; init; } = 48;
}

/// <summary>Projette les modèles déjà traduits. Les gestes ES repassent par le service qui a composé la vue.</summary>
internal static partial class NativePanelViews
{
    private sealed record Item(string Key, string Label, string[] Cells, string Detail = "", string? Image = null,
        bool Disabled = false, bool Group = false, bool Pinned = false, JsonObject? Visual = null);

    internal static NativePanelView? Build(Contenu ranking, ContenuMultiplayer? multi, ContenuDefis? challenges, NelfePlayViewStyle? theme = null, bool richRows = false)
    {
        NativePanelView? Project(bool rich) => multi is not null ? Multiplayer(multi, theme, rich)
            : challenges is not null ? Challenges(challenges, theme, rich) : Ranking(ranking, theme, rich);
        return richRows ? Project(true) ?? Project(false) : Project(false);
    }

    private static NativePanelView? Ranking(Contenu c, NelfePlayViewStyle? theme, bool richRows)
    {
        if (!string.IsNullOrEmpty(c.Attente)) return null;
        var items = c.Evenements is { } events
            ? events.Select(e => new Item(e.NativeKey.Length > 0 ? e.NativeKey : Join(e.Etiquette, e.Qui), e.Qui, Values(e.Etiquette, e.Detail),
                Help(e.Actions ?? []))).ToList()
            : c.Lignes.Select((l,i) => new Item(ScoreKey(l, c.SansPodium),
                l.Joueur, Values(l.Rang.ToString(CultureInfo.CurrentCulture), l.Valeur.ToString("N0", CultureInfo.CurrentCulture), l.Pays),
                Join(l.Ville, l.Salle, l.Monde, l.Quand, l.Motif, !richRows && l.Clear ? "1CC" : "", !richRows && l.ReplayId is not null ? c.EtiquetteReplay : "",
                    l.CestMoi ? c.MaPlace : "", richRows ? null : Help(c.ActionsDeLaLigne)),
                Visual: richRows ? ScoreVisual(c,l,i) : null)).ToList();
        var labels = c.Onglets.Select((t,i) => Join(t, c.Pastilles?.ElementAtOrDefault(i))).ToArray();
        return Compose("ranking", c.Titre, c.NativeRom, labels, c.OngletCourant, items, c.LigneCourante,
            Join(c.Jeu, items.Count == 0 ? c.Message : "", c.MaPlace, c.Pseudo, c.DefierMode), "list", 0, [],
            [.. c.Aides, .. c.ActionsDeLaLigne, .. (c.Evenements?.ElementAtOrDefault(c.LigneCourante)?.Actions ?? []),
                new(c.NativeKeys.Y, Join(c.Defier, c.DefierMode)), new(c.NativeKeys.X, c.SuitLaLigne ? c.SuiviMot : c.SuivreMot)],
            c.NativeKeys, theme: theme);
    }

    private static string ScoreKey(LeaderboardClient.Ligne l, bool personal)
    {
        if (!string.IsNullOrWhiteSpace(l.ReplayId)) return "replay." + l.ReplayId;
        var player = string.IsNullOrWhiteSpace(l.Poignee) ? l.Joueur : l.Poignee;
        return personal ? Join(player, l.Quand) : "player." + player;
    }

    internal static NativePanelView? Multiplayer(ContenuMultiplayer c, NelfePlayViewStyle? theme = null, bool richRows = false)
    {
        if (c.PleinEcran || c.Fin is not null || c.Lancement is not null || c.CaptureDeLAventure is {Length: > 0} ||
            c.PartageDesDegats is not null || c.DecompteFinUtc is not null || c.NativeHoldMs is <200 or >3000 || c.NativeFamily is not ("multiplayer" or "adventure")) return null;
        var adventure = c.NativeFamily == "adventure";
        var fields = string.Join("\n", (c.FicheDeLAventure ?? []).Select(x => Join(x.Etiquette,x.Valeur)));
        var choice = c.Selection?.ElementAtOrDefault(c.SelectionCourante);
        var items = c.ListeDAventures is { } adventures
            ? adventures.Select((l,i) => ChallengeItem(l, i==c.LigneCourante ? fields : "")).ToList()
            : c.Lignes.Select(p => new Item(p.NativeKey.Length > 0 ? p.NativeKey : p.Place is { } n ? "seat." + n : Join(p.Nom,p.Couleur),
                p.Nom, Values(p.Personnage,p.Etat, p.Hote ? p.MotHote : "", p.Pays),
                Join(p.Cote,p.Provisoire,p.Evolution,p.Issue,richRows ? null : p.Barres?.ToString(CultureInfo.InvariantCulture),
                     string.Join(" · ", (p.Stats ?? []).Select(s => Join(s.Libelle,s.Valeur))), richRows ? null : Help(c.Aides)),
                p.Portrait ?? (p.ChoixModifiable ? choice?.Chemin : null), Visual: richRows ? IdentityVisual(p) : null)).ToList();
        var grid = c.ListeDAventures is null && c.Disposition != DispositionDesJoueurs.Liste;
        // Sur le dernier onglet, droite doit atteindre le menu, même dans une rangée de cartes.
        if (c.OngletCourant == c.Onglets.Count - 1 && c.LigneCourante >= 0 &&
            c.LigneCourante % 2 == 0 && c.LigneCourante < items.Count - 1) grid = false;
        var text = Join(c.Badge,c.Info,c.Compte,c.Consigne,c.Bandeau,c.Message,choice?.Nom,c.Pseudo);
        return Compose(c.NativeFamily, richRows ? TitreMultiplayer(c.Logo) : adventure ? "NelfePlay Adventure" : "NelfePlay Multiplayer", c.NativeRom,
            c.Onglets, c.OngletCourant, items,c.LigneCourante,text,grid ? "grid" : "list",2,c.ColonnesDeLaListe ?? [],
            c.Aides,c.NativeKeys,c.NativeRoom,c.NativeHoldMs, theme: theme);
    }

    private static Item ChallengeItem(LigneDeDefi l, string detail, bool pinned=false)
        => new(l.NativeKey.Length == 0 ? Join(l.Nom,l.Regle) : l.NativeKey, l.Nom, Values(l.Colonne1,l.Colonne2),
            Join(l.Regle,l.Mesure,l.Marque,l.Badge,detail), l.Image, l.Grise,l.Groupe,pinned);

    internal static NativePanelView? Challenges(ContenuDefis c, NelfePlayViewStyle? theme = null, bool richRows = false)
    {
        var selected = c.LigneCourante;
        List<Item> items;
        var info=Join(c.Bandeau,c.Types?.ElementAtOrDefault(c.TypeCourant),c.Pseudo);
        var columns=c.Colonnes;
        JsonObject? decoration = null;
        if (c.Selecteur is { } selector)
        {
            items=selector.Lignes.Select(r => new Item(r.Etiquette,r.Etiquette,[r.Valeur], Disabled:!r.Active)).ToList();
            selected=selector.Courante;
            info = richRows ? c.Lignes.ElementAtOrDefault(c.LigneCourante)?.Nom ?? c.Bandeau : selector.Titre;
            if (richRows) decoration = SelectorVisual(c, selector);
            columns=[];
        }
        else if (c.MassRun is { } room)
        {
            if (!richRows) info=Join(info,room.Etat,room.Ligne);
            items=[new Item("room",room.Ligne,Values(Join(room.EtiquetteGauche,room.ValeurGauche),
                Join(room.EtiquetteDroite,room.ValeurDroite)), Join(richRows ? null : room.Pied,c.Action?.Mot),
                Visual: richRows ? MetricVisual(room) : null)];
            selected=0;
        }
        else
        {
            var details=string.Join("\n", c.Fiche.Select(f => Join(f.Etiquette,f.Valeur)));
            items=c.Lignes.Select((l,i)=>ChallengeItem(l,i==selected ? Join(details,c.Action?.Mot) : "",c.LigneEpinglee==i)).ToList();
            if (richRows && c.Bandeaux)
                items = items.Select((item,i) => item.Group ? item : item with { Visual = BannerVisual(c.Lignes[i]) }).ToList();
            if (items.Count==0) info=Join(info,c.Message);
        }
        return Compose("challenges", richRows ? TitreDefis : "NelfePlay", c.NativeRom, c.Onglets, c.OngletCourant, items, selected,info,
            "list",0,columns,c.Action is null ? c.Aides : [.. c.Aides,c.Action],c.NativeKeys,c.Selecteur?.Titre ?? c.NativeContext, keepRight: c.Selecteur is not null, theme: theme ?? NelfePlayThemeViews.Get(c.ActiveThemeView), decoration: decoration);
    }

    private static NativePanelView? Compose(string family,string title,string rom,IReadOnlyList<string> tabs,int tab,
        IReadOnlyList<Item> items,int selected,string info,string layout,int columns,IReadOnlyList<string> headings,
        IReadOnlyList<Aide> help,NativePanelKeys keys,string context="",int holdMs=600, bool keepRight=false, NelfePlayViewStyle? theme = null, JsonObject? decoration = null)
    {
        theme ??= NelfePlayThemeViews.Get(family == "ranking" ? "world-scoring" : family);
        var visibleCells = (int)theme.Number("visibleCells", 8, 1, 8);
        var description = info;
        if (!FitsVisual(decoration) || !Fits(title, 160) || !Fits(description, 512) || tabs.Any(t => !Fits(t, 512)) ||
            headings.Any(h => !Fits(h, 512)) || string.IsNullOrWhiteSpace(rom) || string.IsNullOrWhiteSpace(title) || tab<0 || tab>=tabs.Count ||
            tabs.Any(string.IsNullOrWhiteSpace) || tabs.Distinct(StringComparer.Ordinal).Count()!=tabs.Count ||
            items.Count + 2*tabs.Count + 1 + (selected < 0 || items.Count == 0 ? 1 : 0) > 512 || headings.Count>8) return null;
        var children=new JsonArray();
        var tree=new JsonObject { ["id"]="pages",["type"]="tabs",["children"]=children };
        var ids=new HashSet<string>();
        var focus="";
        string? IdForRow(string tabId,Item item)
        {
            var id=Key("r",tabId,item.Key);
            return ids.Add(id) ? id : null;
        }
        for (int t=0;t<tabs.Count;t++)
        {
            var tid=Key("t",family,tabs[t],t==tab ? context : "");
            var rows=new JsonArray();
            var container=new JsonObject{["type"]=t==tab?layout:"list",["id"]="v."+tid,["children"]=rows};
            children.Add(new JsonObject{["type"]="tab",["id"]=tid,["label"]=tabs[t],["children"]=new JsonArray(container)});
            if (t!=tab) continue;
            focus=tid;
            container["label"]=description;
            if (decoration != null) container["visual"] = decoration;
            // Quand le métier attend encore le choix d’une ligne, conserver une cible neutre.
            // Un focus sur l’onglet lui-même ferait consommer Retour par le navigateur d’ES.
            var idle = selected < 0 || items.Count == 0;
            if (!idle && selected >= items.Count) return null;
            if (layout=="grid") container["columns"]=columns;
            else if (headings.Count>0) container["cells"]=JsonSerializer.SerializeToNode(headings.Take(visibleCells));
            JsonArray rowGroup=rows;
            for(int i=0;i<items.Count;i++)
            {
                var item=items[i];
                var id=IdForRow(tid,item);
                if (id is null || !FitsVisual(item.Visual) || !Fits(item.Label, 512) || !Fits(item.Detail, 2048) ||
                    item.Cells.Length > 8 || item.Cells.Any(cell => !Fits(cell, 512))) return null;
                if(item.Group)
                {
                    if (layout != "list" || i == selected) return null;
                    rowGroup=new JsonArray();
                    rows.Add(new JsonObject{["type"]="group",["id"]=id,["label"]=item.Label,["children"]=rowGroup});
                    continue;
                }
                // Put overflow cells in the detail area. The same row still owns every value and action.
                var detail = item.Detail;
                if (item.Cells.Length > visibleCells)
                {
                    var overflow = item.Cells.Select((value, i) => (value, i))
                        .Where(cell => cell.i >= visibleCells && !string.IsNullOrWhiteSpace(cell.value))
                        .Select(cell => Join(headings.ElementAtOrDefault(cell.i), cell.value));
                    detail = Join(string.Join(" · ", overflow), detail);
                    if (!Fits(detail, 2048)) return null;
                }
                var row=new JsonObject{["id"]=id,["type"]=layout=="grid"?"card":"row",["label"]=item.Label,
                    ["cells"]=JsonSerializer.SerializeToNode(item.Cells.Take(visibleCells))};
                if (item.Visual != null) row["visual"] = item.Visual;
                if (item.Disabled) row["enabled"]=false;
                if (item.Pinned) row["pinned"]=true;
                if (!string.IsNullOrEmpty(detail)) row["description"]=detail;
                if (item.Image is { Length: > 0 } image && File.Exists(image))
                {
                    if (!TryImage(image, out var local)) return null;
                    row["image"] = local;
                }
                if (i==selected)
                {
                    if (item.Disabled) return null;
                    focus=id;
                }
                rowGroup.Add(row);
            }
            if (idle)
            {
                focus = Key("idle", tid);
                var anchor = new JsonObject { ["type"] = layout == "grid" ? "card" : "row",
                    ["id"] = focus, ["label"] = items.Count == 0 ? info : tabs[t] };
                if (items.Count > 0 && items[0].Visual?["kind"]?.GetValue<string>() == "identity")
                    anchor["visual"] = new JsonObject { ["kind"] = "anchor" };
                rows.Add(anchor);
            }
        }
        var bindings=new JsonArray();
        foreach (var button in new[]{"up","down","left","right","accept","back","x","y","pageup","pagedown"})
        {
            if (button == "right" && tab == tabs.Count - 1 && !keepRight) continue;
            var glyph = keys.Glyph(button);
            var prompts = help.Where(h => h.Glyphe.Equals(glyph, StringComparison.OrdinalIgnoreCase) ||
                h.Glyphe.Equals(button, StringComparison.OrdinalIgnoreCase)).ToList();
            var label = prompts.FirstOrDefault(h => !h.NativeHold)?.Mot;
            if (string.IsNullOrWhiteSpace(label)) label = button switch
            {
                "up" => "↑", "down" => "↓", "left" => "←", "right" => "→", "accept" => "✓", "back" => "↩",
                "pageup" => "LB", "pagedown" => "RB", _ => button.ToUpperInvariant()
            };
            if (!Fits(label, 160)) return null;
            bindings.Add(new JsonObject { ["id"] = button, ["scope"] = "pages", ["button"] = button, ["label"] = label, ["gesture"] = "press" });
            if ((family is "adventure" or "multiplayer") && (button is "accept" or "back" or "y"))
            {
                var holdLabel = prompts.FirstOrDefault(h => h.NativeHold)?.Mot ?? label;
                if (!Fits(holdLabel, 160)) return null;
                bindings.Add(new JsonObject { ["id"] = button, ["scope"] = "pages", ["button"] = button,
                    ["label"] = holdLabel, ["gesture"] = "hold", ["holdMs"] = holdMs });
            }
        }
        if (Encoding.UTF8.GetByteCount(tree.ToJsonString())+Encoding.UTF8.GetByteCount(bindings.ToJsonString())>63000) return null;
        return new NativePanelView("nelfe-"+family,title,rom,focus,tree,bindings)
        {
            WidthPercent = (int)theme.Number("widthPercent", 48, 25, 75)
        };
    }

    private static bool Fits(string value, int bytes) => !value.Contains('\0') && Encoding.UTF8.GetByteCount(value) <= bytes;

    private static bool TryImage(string path, out string local)
    {
        local = "";
        try
        {
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
                path.StartsWith("//", StringComparison.Ordinal) || path.Contains("://", StringComparison.Ordinal)) return false;
            if (Path.GetExtension(path).ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg" or ".webp" or ".gif") ||
                new FileInfo(path).Length > 8 * 1024 * 1024) return false;
            local = Path.GetFullPath(path).Replace('\\', '/');
            return Fits(local, 2048);
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private static string Key(string prefix,params string[] values)
    {
        var bytes=JsonSerializer.SerializeToUtf8Bytes(values);
        return prefix+"."+Convert.ToHexString(SHA256.HashData(bytes).AsSpan(0,12));
    }
    private static string Help(IEnumerable<Aide> entries) => string.Join("   ",entries.Select(a => a.Mot).Where(m => m.Length > 0).Distinct());
    private static string[] Values(params string?[] parts) => parts.Select(p=>p??"").ToArray();
    private static string Join(params string?[] values) => string.Join(" · ",values.Where(s=>!string.IsNullOrWhiteSpace(s)));
}
