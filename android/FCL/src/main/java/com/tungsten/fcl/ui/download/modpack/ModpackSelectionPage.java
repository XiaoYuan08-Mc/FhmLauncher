package com.tungsten.fcl.ui.download.modpack;

import android.content.Context;
import android.view.View;
import android.widget.Toast;

import androidx.appcompat.app.AppCompatDialog;

import com.tungsten.fcl.R;
import com.tungsten.fcl.activity.MainActivity;
import com.tungsten.fcl.setting.Profile;
import com.tungsten.fcl.ui.TaskDialog;
import com.tungsten.fcl.ui.UIManager;
import com.tungsten.fcl.ui.main.FhmApi;
import com.tungsten.fcl.util.TaskCancellationAction;
import com.tungsten.fclauncher.utils.FCLPath;
import com.tungsten.fclcore.mod.server.ServerModpackManifest;
import com.tungsten.fclcore.task.FileDownloadTask;
import com.tungsten.fclcore.task.GetTask;
import com.tungsten.fclcore.task.Schedulers;
import com.tungsten.fclcore.task.Task;
import com.tungsten.fclcore.task.TaskExecutor;
import com.tungsten.fclcore.util.gson.JsonUtils;
import com.tungsten.fcllibrary.component.ui.FCLPage;
import com.tungsten.fcllibrary.component.view.FCLLinearLayout;
import com.tungsten.fcllibrary.component.view.FCLTextView;

import java.io.File;
import java.io.IOException;
import java.net.URL;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;

public class ModpackSelectionPage extends FCLPage implements View.OnClickListener {

    private final Profile profile;
    private final String updateVersion;

    private FCLLinearLayout local;
    private FCLLinearLayout remote;
    private FCLLinearLayout server;
    private FCLTextView serverText;

    /** /api/modpacks 里选中的整合包，空表示还没取到 */
    private FhmApi.Modpack serverPack;

    public ModpackSelectionPage(Context context, int id, Profile profile, String updateVersion) {
        super(context, id, R.layout.page_modpack_selection);
        this.profile = profile;
        this.updateVersion = updateVersion;
    }

    @Override
    public void onCreate() {
        super.onCreate();
        local = findViewById(R.id.local);
        remote = findViewById(R.id.remote);
        server = findViewById(R.id.server);
        serverText = findViewById(R.id.server_text);

        local.setOnClickListener(this);
        remote.setOnClickListener(this);
        server.setOnClickListener(this);

        loadServerPack();
    }

    private void onChooseLocalFile() {
        ArrayList<String> suffix = new ArrayList<>();
        suffix.add(".zip");
        suffix.add(".mrpack");
        suffix.add(".7z");
        suffix.add(".rar");
        MainActivity.getInstance().fileLauncher.launchSingleSelection(null, suffix, files -> {
            if (files == null) return;
            File selectedFile = files.get(0).toFile(getActivity(), new File(FCLPath.CACHE_DIR));
            Schedulers.androidUIThread().execute(() -> openLocalPage(selectedFile));
        });
    }

    private void loadServerPack() {
        Thread thread = new Thread(() -> {
            FhmApi.Modpacks packs = FhmApi.modpacks();
            FhmApi.Modpack picked = null;
            if (packs != null && packs.list != null && !packs.list.isEmpty()) {
                if (packs.defaultId != null) {
                    for (FhmApi.Modpack candidate : packs.list) {
                        if (packs.defaultId.equals(candidate.id)) {
                            picked = candidate;
                            break;
                        }
                    }
                }
                if (picked == null) picked = packs.list.get(0);
            }
            FhmApi.Modpack result = picked;
            Schedulers.androidUIThread().execute(() -> applyServerPack(result));
        });
        thread.setDaemon(true);
        thread.start();
    }

    private void applyServerPack(FhmApi.Modpack pack) {
        serverPack = pack;
        if (serverText == null) return;
        if (pack == null) {
            serverText.setText("繁花梦整合包");
            return;
        }
        // 卡片只留名字和版本，MC 版本 / 加载器这类次要信息留给安装页
        StringBuilder text = new StringBuilder("繁花梦整合包");
        if (pack.version != null) text.append(" ").append(pack.version);
        serverText.setText(text.toString());
    }

    private void installServerPack() {
        if (serverPack == null) {
            Toast.makeText(getContext(), "还没取到整合包清单，请稍后再点一次", Toast.LENGTH_SHORT).show();
            loadServerPack();
            return;
        }
        if (serverPack.downloadUrl == null || serverPack.downloadUrl.isEmpty()) {
            Toast.makeText(getContext(), "整合包没有下载地址", Toast.LENGTH_SHORT).show();
            return;
        }
        final FhmApi.Modpack pack = serverPack;
        Thread thread = new Thread(() -> {
            String resolved = resolveDownloadUrl(pack);
            Schedulers.androidUIThread().execute(() -> startPackDownload(resolved));
        });
        thread.setDaemon(true);
        thread.start();
    }

    /** 清单给什么就下什么（GitHub Release 直链），自家镜像只在主线路失败时兜底 */
    private String resolveDownloadUrl(FhmApi.Modpack pack) {
        return pack.downloadUrl;
    }

    /** 主线路失败时才会用到的备用地址，探不到就返回 null */
    private String mirrorUrl(FhmApi.Modpack pack) {
        String name = packFileName(pack);
        if (name == null || name.isEmpty()) return null;
        return FhmApi.BASE + "/files/modpacks/" + android.net.Uri.encode(name);
    }

    /** 从下载地址里抠出文件名：GitHub 直链放在 filename 参数里，自有托管放在路径里 */
    private String packFileName(FhmApi.Modpack pack) {
        String url = pack.downloadUrl;
        if (url == null || url.isEmpty()) return null;
        if (url.startsWith("/files/modpacks/")) {
            return url.substring("/files/modpacks/".length());
        }
        try {
            java.net.URI uri = new java.net.URI(url);
            String query = uri.getQuery();
            if (query != null) {
                for (String pair : query.split("&")) {
                    if (pair.startsWith("filename=")) {
                        String value = java.net.URLDecoder.decode(pair.substring("filename=".length()), "UTF-8");
                        if (!value.isEmpty()) return value;
                    }
                }
            }
            String path = uri.getPath();
            if (path != null) {
                int idx = path.lastIndexOf('/');
                if (idx >= 0 && idx + 1 < path.length()) return path.substring(idx + 1);
            }
        } catch (Exception ignored) {
        }
        return null;
    }

    private void startPackDownload(String downloadUrl) {
        startPackDownload(downloadUrl, mirrorUrl(serverPack));
    }

    private void startPackDownload(String downloadUrl, String fallbackUrl) {
        try {
            URL url = new URL(downloadUrl);
            File target = new File(FCLPath.CACHE_DIR, "fhm-" + serverPack.id + "-" + serverPack.version + ".mrpack");

            TaskDialog taskDialog = new TaskDialog(getContext(), new TaskCancellationAction(AppCompatDialog::dismiss));
            taskDialog.setTitle(getContext().getString(R.string.message_downloading));
            TaskExecutor executor = new FileDownloadTask(url, target, null)
                    .whenComplete(Schedulers.androidUIThread(), e -> {
                        if (e == null) {
                            openLocalPage(target);
                            return;
                        }
                        if (fallbackUrl != null && !fallbackUrl.equals(downloadUrl)) {
                            taskDialog.dismiss();
                            if (target.exists() && !target.delete()) {
                                // 残留的分片会影响下一次下载，删不掉就直接报错
                                Toast.makeText(getContext(), "下载整合包失败：本地文件被占用，请清理缓存后重试", Toast.LENGTH_LONG).show();
                                return;
                            }
                            Toast.makeText(getContext(), "主线路下载失败，改用备用线路", Toast.LENGTH_SHORT).show();
                            startPackDownload(fallbackUrl, null);
                            return;
                        }
                        Toast.makeText(getContext(), "下载整合包失败：网络连接中断，可换个网络或稍后再试", Toast.LENGTH_LONG).show();
                    }).executor();
            taskDialog.setExecutor(executor);
            taskDialog.show();
            executor.start();
        } catch (IOException e) {
            Toast.makeText(getContext(), e.getMessage(), Toast.LENGTH_SHORT).show();
        }
    }

    private void openLocalPage(File modpackFile) {
        LocalModpackPage page = new LocalModpackPage(getContext(), FCLPage.PAGE_ID_TEMP, profile, updateVersion, modpackFile);
        if (updateVersion == null) {
            UIManager.getInstance().getDownloadUI().dismissCurrentTempPage();
            UIManager.getInstance().getDownloadUI().showTempPage(page);
        } else {
            UIManager.getInstance().getManageUI().dismissCurrentTempPage();
            UIManager.getInstance().getManageUI().showTempPage(page);
        }
    }

    private void onChooseRemoteFile() {
        ModpackUrlDialog dialog = new ModpackUrlDialog(getContext(), urlString -> {
            try {
                URL url = new URL(urlString);
                if (urlString.endsWith("server-manifest.json")) {
                    // if urlString ends with .json, we assume that the url is server-manifest.json
                    TaskDialog taskDialog = new TaskDialog(getContext(), new TaskCancellationAction(AppCompatDialog::dismiss));
                    taskDialog.setTitle(getContext().getString(R.string.message_downloading));
                    TaskExecutor executor = new GetTask(url).whenComplete(Schedulers.androidUIThread(), (result, e) -> {
                        ServerModpackManifest manifest = JsonUtils.fromMaybeMalformedJson(result, ServerModpackManifest.class);
                        if (manifest == null) {
                            Toast.makeText(getContext(), getContext().getString(R.string.modpack_type_server_malformed), Toast.LENGTH_SHORT).show();
                        } else if (e == null) {
                            RemoteModpackPage page = new RemoteModpackPage(getContext(), FCLPage.PAGE_ID_TEMP, profile, updateVersion, manifest);
                            if (updateVersion == null) {
                                UIManager.getInstance().getDownloadUI().dismissCurrentTempPage();
                                UIManager.getInstance().getDownloadUI().showTempPage(page);
                            } else {
                                UIManager.getInstance().getManageUI().dismissCurrentTempPage();
                                UIManager.getInstance().getManageUI().showTempPage(page);
                            }
                        } else {
                            Toast.makeText(getContext(), e.getMessage(), Toast.LENGTH_SHORT).show();
                        }
                    }).executor();
                    taskDialog.setExecutor(executor);
                    taskDialog.show();
                    executor.start();
                } else {
                    // otherwise we still consider the file as modpack zip file
                    // since casually the url may not ends with ".zip"
                    Path modpack = Files.createTempFile("modpack", ".zip");

                    TaskDialog taskDialog = new TaskDialog(getContext(), new TaskCancellationAction(AppCompatDialog::dismiss));
                    taskDialog.setTitle(getContext().getString(R.string.message_downloading));
                    TaskExecutor executor = new FileDownloadTask(url, modpack.toFile(), null)
                            .whenComplete(Schedulers.androidUIThread(), e -> {
                                if (e == null) {
                                    LocalModpackPage page = new LocalModpackPage(getContext(), FCLPage.PAGE_ID_TEMP, profile, updateVersion, modpack.toFile());
                                    if (updateVersion == null) {
                                        UIManager.getInstance().getDownloadUI().dismissCurrentTempPage();
                                        UIManager.getInstance().getDownloadUI().showTempPage(page);
                                    } else {
                                        UIManager.getInstance().getManageUI().dismissCurrentTempPage();
                                        UIManager.getInstance().getManageUI().showTempPage(page);
                                    }
                                } else {
                                    Toast.makeText(getContext(), e.getMessage(), Toast.LENGTH_SHORT).show();
                                }
                            }).executor();
                    taskDialog.setExecutor(executor);
                    taskDialog.show();
                    executor.start();
                }
            } catch (IOException e) {
                Toast.makeText(getContext(), e.getMessage(), Toast.LENGTH_SHORT).show();
            }
        });
        dialog.show();
    }



    @Override
    public void onClick(View v) {
        if (v == local) {
            onChooseLocalFile();
        }
        if (v == remote) {
            onChooseRemoteFile();
        }
        if (v == server) {
            installServerPack();
        }
    }
}
