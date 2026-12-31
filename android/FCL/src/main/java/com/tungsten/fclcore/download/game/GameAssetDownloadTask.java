/*
 * Hello Minecraft! Launcher
 * Copyright (C) 2020  huangyuhui <huanghongxun2008@126.com> and contributors
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with this program.  If not, see <https://www.gnu.org/licenses/>.
 */
package com.tungsten.fclcore.download.game;

import com.google.gson.JsonParseException;
import com.mio.core.FhmCore;
import com.mio.core.FhmCoreAvailability;
import com.tungsten.fclcore.download.AbstractDependencyManager;
import com.tungsten.fclcore.game.AssetIndex;
import com.tungsten.fclcore.game.AssetIndexInfo;
import com.tungsten.fclcore.game.AssetObject;
import com.tungsten.fclcore.game.Version;
import com.tungsten.fclcore.task.FileDownloadTask;
import com.tungsten.fclcore.task.Task;
import com.tungsten.fclcore.util.CacheRepository;
import com.tungsten.fclcore.util.Logging;
import com.tungsten.fclcore.util.gson.JsonUtils;
import com.tungsten.fclcore.util.io.FileUtils;

import java.io.IOException;
import java.net.URL;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.Collection;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.logging.Level;

public final class GameAssetDownloadTask extends Task<Void> {
    
    private final AbstractDependencyManager dependencyManager;
    private final Version version;
    private final AssetIndexInfo assetIndexInfo;
    private final Path assetIndexFile;
    private final boolean integrityCheck;
    private final List<Task<?>> dependents = new ArrayList<>(1);
    private final List<Task<?>> dependencies = new ArrayList<>();

    /**
     * Constructor.
     *
     * @param dependencyManager the dependency manager that can provides {@link com.tungsten.fclcore.game.GameRepository}
     * @param version the game version
     */
    public GameAssetDownloadTask(AbstractDependencyManager dependencyManager, Version version, boolean forceDownloadingIndex, boolean integrityCheck) {
        this.dependencyManager = dependencyManager;
        this.version = version.resolve(dependencyManager.getGameRepository());
        this.assetIndexInfo = this.version.getAssetIndex();
        this.assetIndexFile = dependencyManager.getGameRepository().getIndexFile(version.getId(), assetIndexInfo.getId());
        this.integrityCheck = integrityCheck;

        setStage("fcl.install.assets");
        dependents.add(new GameAssetIndexDownloadTask(dependencyManager, this.version, forceDownloadingIndex));
    }

    @Override
    public Collection<Task<?>> getDependents() {
        return dependents;
    }

    @Override
    public Collection<Task<?>> getDependencies() {
        return dependencies;
    }

    @Override
    public void execute() throws Exception {
        AssetIndex index;
        try {
            index = JsonUtils.fromNonNullJson(FileUtils.readText(assetIndexFile), AssetIndex.class);
        } catch (IOException | JsonParseException e) {
            throw new GameAssetIndexDownloadTask.GameAssetIndexMalformedException();
        }

        int progress = 0;
        List<AssetObject> pending = new ArrayList<>();
        List<Path> pendingFiles = new ArrayList<>();
        List<String> pendingUrls = new ArrayList<>();

        for (AssetObject assetObject : index.getObjects().values()) {
            if (isCancelled())
                throw new InterruptedException();

            Path file = dependencyManager.getGameRepository().getAssetObject(version.getId(), assetIndexInfo.getId(), assetObject);
            boolean download = !Files.isRegularFile(file);
            try {
                if (!download && integrityCheck && !assetObject.validateChecksum(file, true))
                    download = true;
            } catch (IOException e) {
                Logging.LOG.log(Level.WARNING, "Unable to calc hash value of file " + file, e);
            }
            if (download) {
                List<URL> urls = dependencyManager.getDownloadProvider().getAssetObjectCandidates(assetObject.getLocation());
                if (urls.isEmpty()) {
                    dependencies.add(buildTask(assetObject, file, urls));
                } else {
                    // 先收集，扫描结束后一次性交给 fhm-core 批量下载
                    pending.add(assetObject);
                    pendingFiles.add(file);
                    pendingUrls.add(urls.get(0).toString());
                }
            } else {
                dependencyManager.getCacheRepository().tryCacheFile(file, CacheRepository.SHA1, assetObject.getHash());
            }

            updateProgress(++progress, index.getObjects().size());
        }

        if (!pending.isEmpty() && !downloadWithCore(pending, pendingFiles, pendingUrls)) {
            // fhm-core 不可用或整体失败：按原路径逐个建任务
            for (int i = 0; i < pending.size(); i++) {
                List<URL> urls = dependencyManager.getDownloadProvider()
                        .getAssetObjectCandidates(pending.get(i).getLocation());
                dependencies.add(buildTask(pending.get(i), pendingFiles.get(i), urls));
            }
        }

        if (!dependencies.isEmpty()) {
            getProperties().put("total", dependencies.size());
            notifyPropertiesChanged();
        }
    }

    /**
     * 用 fhm-core 一次性下载整批资源。返回 true 表示这批已经处理完
     * （成功，或个别失败项已自行补回 dependencies）；false 表示整体不可用，
     * 调用方按原路径重来。
     */
    private boolean downloadWithCore(List<AssetObject> objects, List<Path> files, List<String> urls) {
        if (!FhmCoreAvailability.INSTANCE.getAvailable())
            return false;

        List<FhmCore.PlanFile> plan = new ArrayList<>(objects.size());
        Map<String, Integer> byLabel = new HashMap<>();
        Map<String, Integer> byPath = new HashMap<>();
        for (int i = 0; i < objects.size(); i++) {
            AssetObject object = objects.get(i);
            plan.add(new FhmCore.PlanFile(
                    urls.get(i),
                    files.get(i).toString(),
                    object.getHash(),
                    object.getSize(),
                    object.getHash()));
            byLabel.put(object.getHash(), i);
            byPath.put(files.get(i).toString(), i);
        }

        final int total = plan.size();
        try {
            FhmCore.DownloadReport report = FhmCore.INSTANCE.download(
                    plan, 16, (done, count, bytes, size) -> updateProgress(done, total));

            for (FhmCore.DownloadReport.Failure failure : report.getFailures()) {
                // 先用 path 精确定位；只有 path 解析失败时才退回 hash，避免同 hash 多文件时命中最后一个。
                Integer at = byPath.get(pathOf(failure.getTarget()));
                if (at == null) at = byLabel.get(labelOf(failure.getTarget()));
                if (at == null) {
                    Logging.LOG.log(Level.WARNING, "fhm-core 下载失败且无法定位文件：" + failure.getTarget() + " -> " + failure.getError());
                    continue;
                }
                List<URL> candidates = dependencyManager.getDownloadProvider()
                        .getAssetObjectCandidates(objects.get(at).getLocation());
                dependencies.add(buildTask(objects.get(at), files.get(at), candidates));
            }
            Logging.LOG.log(Level.INFO, "fhm-core 资源下载完成：downloaded=" + report.getDownloaded()
                    + ", skipped=" + report.getSkipped() + ", bytes=" + report.getBytes()
                    + ", failures=" + report.getFailures().size());
            return true;
        } catch (Throwable e) {
            Logging.LOG.log(Level.WARNING, "fhm-core 批量下载异常，回落到内置下载器", e);
            return false;
        }
    }

    /** fhm-core 的失败项格式是「label (path)」，label 用的是资源 hash。 */
    private static String labelOf(String target) {
        if (target == null) return "";
        int at = target.indexOf(" (");
        return at > 0 ? target.substring(0, at) : target;
    }

    /** 同一 hash 对应多个文件时，用「path」部分精确定位。 */
    private static String pathOf(String target) {
        if (target == null) return "";
        int open = target.lastIndexOf(" (");
        int close = target.endsWith(")") ? target.length() - 1 : -1;
        return open >= 0 && close > open ? target.substring(open + 2, close) : "";
    }

    private Task<?> buildTask(AssetObject assetObject, Path file, List<URL> urls) {
        FileDownloadTask task = new FileDownloadTask(urls, file.toFile(), new FileDownloadTask.IntegrityCheck("SHA-1", assetObject.getHash()));
        task.setName(assetObject.getHash());
        task.setCandidate(dependencyManager.getCacheRepository().getCommonDirectory()
                .resolve("assets").resolve("objects").resolve(assetObject.getLocation()));
        task.setCacheRepository(dependencyManager.getCacheRepository());
        task.setCaching(true);
        return task.withCounter("fcl.install.assets");
    }

    public static final boolean DOWNLOAD_INDEX_FORCIBLY = true;
    public static final boolean DOWNLOAD_INDEX_IF_NECESSARY = false;
}
