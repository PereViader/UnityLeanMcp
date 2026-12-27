namespace UnityEngine.UI
{
    public class Graphic : MonoBehaviour
    {
        public virtual Material? material { get; set; }
        public virtual Material? defaultMaterial { get; set; }
        public bool raycastTarget { get; set; } = true;
    }

    public class MaskableGraphic : Graphic { }

    public class Image : MaskableGraphic { }

    public class Text : MaskableGraphic
    {
        public string text { get; set; } = string.Empty;
    }
}
