// Model objects for the MCML "All apps" page (AllApps.mcml). Public
// properties only — MCML binds to them by name.
//
// C# 3 / .NET 3.5.

using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.MediaCenter;
using Microsoft.MediaCenter.Hosting;
using Microsoft.MediaCenter.UI;
using SoftSled.Components.VirtualChannel;
using SoftSled.Host;

namespace SoftSled.WmcAddIn {

    public class AllAppsPage : ModelItem {
        private readonly ArrayListDataSet _apps;

        public AllAppsPage(List<CatalogApp> apps) {
            _apps = new ArrayListDataSet(this);
            foreach (CatalogApp a in apps) _apps.Add(new AppTile(this, a));
        }

        public string Title { get { return "Extender Apps"; } }
        public ArrayListDataSet Apps { get { return _apps; } }
    }

    public class AppTile : ModelItem {
        private readonly CatalogApp _app;
        private readonly Image _focus;
        private readonly Image _inactive;

        public AppTile(IModelItemOwner owner, CatalogApp app) : base(owner) {
            _app = app;
            _focus = new Image("file://" + app.FocusPath);
            _inactive = new Image("file://" + app.InactivePath);
        }

        public string Name { get { return _app.Name; } }
        public Image FocusImage { get { return _focus; } }
        public Image InactiveImage { get { return _inactive; } }

        /// <summary>Invoked from MCML when the tile is clicked. The channel
        /// round trip runs off the UI thread.</summary>
        public void Launch() {
            string id = _app.Id, name = _app.Name;
            ThreadPool.QueueUserWorkItem(delegate { AppsAddIn.LaunchApp(id, name); });
        }
    }
}
