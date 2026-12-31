package com.tungsten.fcl.ui.account;

import android.content.Context;
import android.view.View;

import androidx.recyclerview.widget.LinearLayoutManager;
import androidx.recyclerview.widget.RecyclerView;

import com.tungsten.fcl.R;
import com.tungsten.fcl.setting.Accounts;
import com.tungsten.fclcore.auth.Account;
import com.tungsten.fclcore.auth.offline.OfflineAccount;
import com.tungsten.fcllibrary.component.ui.FCLCommonUI;

import java.util.ArrayList;
import java.util.stream.Collectors;

/**
 * 账户管理：只保留微软正版登录，离线账户与外置登录入口已移除。
 */
public class AccountUI extends FCLCommonUI implements View.OnClickListener {

    private View addMicrosoftAccount;

    private RecyclerView recyclerView;
    private AccountListAdapter accountListAdapter;

    public AccountUI(Context context, int id) {
        super(context, id);
    }

    @Override
    public void onCreate() {
        super.onCreate();

        addMicrosoftAccount = findViewById(R.id.microsoft);
        addMicrosoftAccount.setOnClickListener(this);

        recyclerView = findViewById(R.id.recycler_view);
        recyclerView.setLayoutManager(new LinearLayoutManager(getContext()));

        // 首次创建即刷新账户列表（原 onStart 生命周期，页面随重建重新初始化）
        loadAccounts();
    }

    public void loadAccounts() {
        ArrayList<AccountListItem> accountList = Accounts.getAccounts().stream()
                .filter(account -> !(account instanceof OfflineAccount))
                .map(account -> new AccountListItem(getContext(), account))
                .collect(Collectors.toCollection(ArrayList::new));
        if (accountListAdapter == null) {
            accountListAdapter = new AccountListAdapter(getContext(), accountList);
            recyclerView.setAdapter(accountListAdapter);
        } else {
            accountListAdapter.refresh(accountList);
        }
    }

    @Override
    public void onClick(View view) {
        if (view == addMicrosoftAccount) {
            CreateAccountDialog dialog = new CreateAccountDialog(getContext(), Accounts.FACTORY_MICROSOFT);
            dialog.show();
        }
    }

}
