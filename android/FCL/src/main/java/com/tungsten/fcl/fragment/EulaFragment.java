package com.tungsten.fcl.fragment;

import static com.tungsten.fclcore.util.Logging.LOG;

import android.app.Activity;
import android.content.Context;
import android.os.Bundle;
import android.text.util.Linkify;
import android.view.LayoutInflater;
import android.view.View;
import android.view.ViewGroup;
import android.widget.ScrollView;

import androidx.annotation.NonNull;
import androidx.annotation.Nullable;
import androidx.core.graphics.ColorUtils;
import androidx.core.text.method.LinkMovementMethodCompat;

import com.google.android.material.tabs.TabLayout;
import com.tungsten.fcl.R;
import com.tungsten.fcl.activity.SplashActivity;
import com.tungsten.fcl.util.LegalAgreement;
import com.tungsten.fcllibrary.component.FCLFragment;
import com.tungsten.fcllibrary.component.theme.ThemeData;
import com.tungsten.fcllibrary.component.theme.ThemeEngine;
import com.tungsten.fcllibrary.component.view.FCLButton;
import com.tungsten.fcllibrary.component.view.FCLProgressBar;
import com.tungsten.fcllibrary.component.view.FCLTabLayout;
import com.tungsten.fcllibrary.component.view.FCLTextView;

import java.io.IOException;
import java.util.logging.Level;

/**
 * 用户协议与隐私政策确认页：启动流程的第一步（首次启动或协议版本更新后显示）。
 * 同意前不申请权限、不联网；同意后交回 {@link SplashActivity} 继续权限申请与初始化，不同意则退出。
 */
public class EulaFragment extends FCLFragment implements View.OnClickListener {

    private final LegalAgreement.Document[] documents = LegalAgreement.Document.values();
    /** 与 documents 一一对应的文档内容，加载完成前为 null */
    private final String[] contents = new String[documents.length];

    private FCLProgressBar progressBar;
    private FCLTabLayout tabLayout;
    private ScrollView scrollView;
    private FCLTextView content;
    private FCLButton agree;
    private FCLButton disagree;

    @Nullable
    @Override
    public View onCreateView(@NonNull LayoutInflater inflater, @Nullable ViewGroup container, @Nullable Bundle savedInstanceState) {
        View view = inflater.inflate(R.layout.fragment_eula, container, false);

        progressBar = findViewById(view, R.id.progress);
        tabLayout = findViewById(view, R.id.tab_layout);
        scrollView = findViewById(view, R.id.eula_parent);
        content = findViewById(view, R.id.eula);
        agree = findViewById(view, R.id.next);
        disagree = findViewById(view, R.id.disagree);

        agree.setOnClickListener(this);
        disagree.setOnClickListener(this);
        tabLayout.addOnTabSelectedListener(new TabLayout.OnTabSelectedListener() {
            @Override
            public void onTabSelected(TabLayout.Tab tab) {
                showDocument(tab.getPosition());
            }

            @Override
            public void onTabUnselected(TabLayout.Tab tab) {

            }

            @Override
            public void onTabReselected(TabLayout.Tab tab) {

            }
        });

        loadDocuments();
        applyFhmStyle(view);
        view.post(() -> applyFhmStyle(view));
        // FCLButton / FCLTabLayout 自己注册了主题回调，会把奶油色再刷回来；
        // 在它们之后注册同一套回调，保证每次刷新后仍是白底 + 主色 + 墨黑页签
        ThemeEngine.getInstance().registerEvent(agree, () -> applyFhmStyle(agree));
        ThemeEngine.getInstance().registerEvent(disagree, () -> applyFhmStyle(disagree));
        ThemeEngine.getInstance().registerEvent(tabLayout, () -> applyFhmStyle(tabLayout));

        return view;
    }

    /** 纯白页 + 主色同意按钮 + 纯文字退出按钮 + 墨黑页签 */
    private void applyFhmStyle(View any) {
        if (any == null) return;
        if (agree != null) {
            agree.setBackgroundResource(R.drawable.bg_fhm_btn_primary);
            agree.setBackgroundTintList(null);
            agree.setTextColor(0xFFFFFFFF);
            agree.setAlpha(agree.isEnabled() ? 1f : 0.45f);
        }
        if (disagree != null) {
            disagree.setBackground(null);
            disagree.setBackgroundTintList(null);
            disagree.setTextColor(0xFF8A8A8E);
        }
        if (tabLayout != null) {
            tabLayout.setBackgroundColor(0xFFFFFFFF);
            tabLayout.setBackgroundTintList(null);
            tabLayout.setSelectedTabIndicatorColor(0xFF17171A);
            tabLayout.setTabTextColors(0xFF8A8A8E, 0xFF17171A);
        }
    }

    private void loadDocuments() {
        Context context = requireContext();
        new Thread(() -> {
            String[] loaded = new String[documents.length];
            for (int i = 0; i < documents.length; i++) {
                try {
                    loaded[i] = LegalAgreement.load(context, documents[i]);
                } catch (IOException e) {
                    LOG.log(Level.WARNING, "Failed to load legal document " + documents[i], e);
                    loaded[i] = context.getString(R.string.legal_load_failed);
                }
            }
            Activity activity = getActivity();
            if (activity != null) {
                activity.runOnUiThread(() -> {
                    if (getView() == null)
                        return;
                    System.arraycopy(loaded, 0, contents, 0, contents.length);
                    progressBar.setVisibility(View.GONE);
                    agree.setEnabled(true);
                    agree.setAlpha(1f);
                    applyFhmStyle(getView());
                    showDocument(tabLayout.getSelectedTabPosition());
                });
            }
        }, "Legal Document Loader").start();
    }

    private void showDocument(int position) {
        if (position < 0 || position >= contents.length || contents[position] == null)
            return;
        content.setText(contents[position]);
        Linkify.addLinks(content, Linkify.WEB_URLS);
        content.setMovementMethod(LinkMovementMethodCompat.getInstance());
        // 页面固定纯白，链接统一用主色即可
        content.setLinkTextColor(0xFF5E6AD2);
        scrollView.scrollTo(0, 0);
    }

    @Override
    public void onClick(View view) {
        if (!(getActivity() instanceof SplashActivity))
            return;
        SplashActivity activity = (SplashActivity) getActivity();
        if (view == agree) {
            LegalAgreement.accept(activity);
            activity.onLegalAgreementAccepted();
        } else if (view == disagree) {
            activity.finish();
        }
    }
}
