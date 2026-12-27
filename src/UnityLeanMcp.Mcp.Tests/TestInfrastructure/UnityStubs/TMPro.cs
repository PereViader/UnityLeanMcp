namespace TMPro
{
    public class TMP_Text : UnityEngine.UI.MaskableGraphic
    {
        public string text { get; set; } = string.Empty;
        public UnityEngine.Material? fontSharedMaterial { get; set; }
        public UnityEngine.Material[]? fontSharedMaterials { get; set; }
    }

    public class TextMeshProUGUI : TMP_Text { }

    public class TextMeshPro : TMP_Text { }
}
