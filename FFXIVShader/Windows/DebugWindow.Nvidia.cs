using System.Diagnostics;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using FFXIVShader.Render;

namespace FFXIVShader.Windows;

/// <summary>The box that fetches NVIDIA's files (NvidiaFiles), shown until they are in place.</summary>
public sealed partial class DebugWindow
{
    private bool licenceRead;

    private void DrawNvidia()
    {
        var state = NvidiaFiles.Now;
        if (state == NvidiaFiles.State.Ready && NvidiaFiles.Message.Length == 0) return;
        ImGui.PushStyleColor(ImGuiCol.ChildBg, new Vector4(0.16f, 0.2f, 0.12f, 1));
        var height = state == NvidiaFiles.State.AwaitingConsent ? 330f : 110f;
        if (ImGui.BeginChild("nvidia", new Vector2(0, height), true))
        {
            ImGui.TextColored(new Vector4(0.6f, 1f, 0.4f, 1), "NVIDIA Ray Reconstruction");
            switch (state)
            {
                case NvidiaFiles.State.Checking:
                    ImGui.TextDisabled("Checking NVIDIA's files...");
                    break;
                case NvidiaFiles.State.Missing:
                case NvidiaFiles.State.Failed:
                    ImGui.TextWrapped("Our renderer cleans its picture with NVIDIA's Ray Reconstruction (DLSS). NVIDIA doesn't allow this plugin to " +
                                      $"include it, so it is fetched once from NVIDIA's own release on GitHub (Streamline SDK {NvidiaFiles.Version}, " +
                                      $"{NvidiaFiles.PackageBytes / 1_000_000} MB). You'll see NVIDIA's licence before anything is installed. Needs an NVIDIA RTX card.");
                    if (ImGui.Button($"Download from NVIDIA ({NvidiaFiles.PackageBytes / 1_000_000} MB)")) NvidiaFiles.StartDownload();
                    ImGui.SameLine();
                    if (ImGui.SmallButton("NVIDIA's release page")) Open(NvidiaFiles.ReleasePage);
                    break;
                case NvidiaFiles.State.Downloading:
                    var share = (float)System.Threading.Interlocked.Read(ref NvidiaFiles.Downloaded) / NvidiaFiles.PackageBytes;
                    ImGui.ProgressBar(share, new Vector2(-90, 0), $"{share * 100:F0}% of {NvidiaFiles.PackageBytes / 1_000_000} MB");
                    ImGui.SameLine();
                    if (ImGui.Button("Stop")) NvidiaFiles.CancelDownload();
                    break;
                case NvidiaFiles.State.AwaitingConsent:
                    ImGui.TextWrapped("Downloaded and checked. Please read NVIDIA's licences; the files are only installed if you accept them.");
                    if (ImGui.BeginChild("licences", new Vector2(0, 200), true))
                    {
                        foreach (var (title, text) in NvidiaFiles.LicenceTexts)
                        {
                            ImGui.TextColored(new Vector4(1f, 0.85f, 0.5f, 1), title);
                            ImGui.TextWrapped(text);
                            ImGui.Separator();
                        }
                        if (ImGui.GetScrollY() >= ImGui.GetScrollMaxY() - 5) licenceRead = true;
                    }
                    ImGui.EndChild();
                    using (Dalamud.Interface.Utility.Raii.ImRaii.Disabled(!licenceRead))
                        if (ImGui.Button("I accept NVIDIA's licences: install")) NvidiaFiles.Accept();
                    ImGui.SameLine();
                    if (ImGui.Button("Decline (delete the download)")) NvidiaFiles.Decline();
                    if (!licenceRead) { ImGui.SameLine(); ImGui.TextDisabled("(scroll to the end to accept)"); }
                    break;
                case NvidiaFiles.State.Installing:
                    ImGui.TextDisabled("Installing...");
                    break;
            }
            if (NvidiaFiles.Message.Length > 0) ImGui.TextWrapped(NvidiaFiles.Message);
        }
        ImGui.EndChild();
        ImGui.PopStyleColor();
    }

    private static void Open(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
}
