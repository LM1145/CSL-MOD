using ICities;

namespace NodeLoadRefresh
{
    public sealed class NodeLoadRefreshMod : IUserMod
    {
        public string Name
        {
            get { return "Node Load Refresh"; }
        }

        public string Description
        {
            get
            {
                return "Keeps Node Controller Renewal's load-time node updates when More Nodes/Segments clears pending network work. Does not edit saves.";
            }
        }

        public void OnEnabled()
        {
            NodeLoadRefreshPlugin.Enable();
        }

        public void OnDisabled()
        {
            NodeLoadRefreshPlugin.Disable();
        }
    }

    public sealed class NodeLoadRefreshLoadingExtension : LoadingExtensionBase
    {
        public override void OnCreated(ILoading loading)
        {
            NodeLoadRefreshPlugin.Retry("loading extension created");
        }

        public override void OnLevelLoaded(LoadMode mode)
        {
            NodeLoadRefreshPlugin.OnLevelLoaded(mode);
        }

        public override void OnLevelUnloading()
        {
            NodeLoadRefreshPlugin.ClearCaptured("level unloading");
        }
    }
}
