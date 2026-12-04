using System.Buffers.Binary;
using Avalonia.Platform.Storage;
using Remote.Core;

namespace Remote.Desktop;

internal sealed partial class SessionWindow
{
    private async Task PickFiles()
    {
        var active = session;
        if (active == null || (!active.CanPasteFiles && !active.CanUploadToDirectory) || connection == null) return;
        string directory = vncDirectory.Text?.Trim() ?? ""; var ct = connection.Token;
        if (active.CanUploadToDirectory && directory.Length == 0) { status.Text = "请先填写 VNC 远端目标目录。"; vncDirectory.Focus(); return; }
        try
        {
            var items = await StorageProvider.OpenFilePickerAsync(new() { Title = "发送到远端当前文件夹", AllowMultiple = true });
            if (session != active || items.Count == 0) return;
            if (items.Count > 128) { status.Text = "每次可发送至多 128 个文件。"; return; }
            var files = items.Select(f => LocalClipboardFile.FromFile(f.TryGetLocalPath() ?? throw new IOException("无法读取所选文件。"))).ToArray();
            if (active.CanUploadToDirectory)
            {
                foreach (var file in files) await active.UploadToDirectory(file,directory,ct);
                status.Text = $"远端已确认写入 {files.Length} 个文件。";
            }
            else { active.Send(new(InputKind.PasteFiles,Files:files)); status.Text = "已向远端当前文件夹发送粘贴请求。"; }
            screen.Focus();
        }
        catch (Exception e) { status.Text = e.GetBaseException().Message; }
    }
    private async Task SaveRemoteFiles()
    {
        var active = session; var selection = active?.RemoteFiles;
        if (saving || active == null || selection == null || connection == null) return;
        var ct = connection.Token; saving = true; saveFiles.IsEnabled = false;
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new() { Title = "选择接收远端文件的本机目录" });
            if (folders.Count == 0 || folders[0].TryGetLocalPath() is not { } folder || session != active) return;
            int saved = 0;
            foreach (var file in selection.Items)
            {
                long size = file.Size >= 0 ? file.Size : BinaryPrimitives.ReadInt64LittleEndian(await active.ReadRemoteFile(selection.Revision,file.Index,0,8,true,ct));
                if (size < 0 || size > uint.MaxValue) throw new IOException("远端文件大小超过本次协商范围。");
                string temp = Path.Combine(folder,".remote-" + Guid.NewGuid().ToString("N") + ".part");
                try
                {
                    await using (var output = new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,true))
                    {
                        for (long offset = 0; offset < size;)
                        {
                            var bytes = await active.ReadRemoteFile(selection.Revision,file.Index,offset,(int)Math.Min(262144,size-offset),false,ct);
                            if (bytes.Length == 0) throw new EndOfStreamException("文件未接收完整。");
                            await output.WriteAsync(bytes,ct); offset += bytes.Length;
                        }
                    }
                    File.Move(temp,Path.Combine(folder,file.Name)); saved++;
                }
                finally { File.Delete(temp); }
            }
            status.Text = $"已保存 {saved} 个文件。";
        }
        catch (Exception e) { status.Text = "文件接收中断 · " + e.GetBaseException().Message; }
        finally { saving = false; saveFiles.IsEnabled = true; }
    }
}
