package com.tungsten.fclcore.auth.microsoft;

import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyProperties;
import android.util.Base64;
import android.util.Log;

import java.nio.charset.StandardCharsets;
import java.security.KeyStore;
import java.util.concurrent.ConcurrentHashMap;

import javax.crypto.Cipher;
import javax.crypto.KeyGenerator;
import javax.crypto.SecretKey;
import javax.crypto.spec.GCMParameterSpec;

/**
 * 微软令牌的 Android Keystore 封装。
 *
 * <p>accounts.json 里只落盘 {@code enc:v1:<base64(iv+ciphertext)>}，明文 token
 * 只存在于进程内存。旧版本留下的明文会在下一次保存时自动迁移为密文；
 * 解密失败会抛异常，让 Accounts 丢掉失效账户并要求重新登录。</p>
 */
final class TokenVault {
    private static final String TAG = "FhmTokenVault";
    private static final String PREFIX = "enc:v1:";
    private static final String KEY_ALIAS = "fhm-token-vault-v1";
    private static final int IV_BYTES = 12;
    private static final int TAG_BITS = 128;
    private static final ConcurrentHashMap<String, String> CACHE = new ConcurrentHashMap<>();

    private TokenVault() {
    }

    static String encrypt(String plain) {
        if (plain == null || plain.isEmpty() || plain.startsWith(PREFIX)) return plain;
        String cached = CACHE.get(plain);
        if (cached != null) return cached;
        try {
            Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
            cipher.init(Cipher.ENCRYPT_MODE, key());
            byte[] iv = cipher.getIV();
            byte[] encrypted = cipher.doFinal(plain.getBytes(StandardCharsets.UTF_8));
            byte[] packed = new byte[iv.length + encrypted.length];
            System.arraycopy(iv, 0, packed, 0, iv.length);
            System.arraycopy(encrypted, 0, packed, iv.length, encrypted.length);
            String value = PREFIX + Base64.encodeToString(packed, Base64.NO_WRAP);
            CACHE.put(plain, value);
            return value;
        } catch (Exception e) {
            // Keystore 不可用时宁可这次不落盘，也不能把明文令牌写进 accounts.json。
            // 下次启动会因缺少 token 丢掉这个账户，玩家重新登录即可。
            Log.e(TAG, "令牌加密失败，本次不持久化", e);
            return null;
        }
    }

    static String decrypt(String stored) {
        if (stored == null || !stored.startsWith(PREFIX)) return stored;
        try {
            byte[] packed = Base64.decode(stored.substring(PREFIX.length()), Base64.NO_WRAP);
            if (packed.length <= IV_BYTES) throw new IllegalArgumentException("密文长度不足");
            byte[] iv = new byte[IV_BYTES];
            byte[] encrypted = new byte[packed.length - IV_BYTES];
            System.arraycopy(packed, 0, iv, 0, IV_BYTES);
            System.arraycopy(packed, IV_BYTES, encrypted, 0, encrypted.length);
            Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
            cipher.init(Cipher.DECRYPT_MODE, key(), new GCMParameterSpec(TAG_BITS, iv));
            return new String(cipher.doFinal(encrypted), StandardCharsets.UTF_8);
        } catch (Exception e) {
            throw new IllegalArgumentException("微软令牌解密失败，请重新登录", e);
        }
    }

    private static synchronized SecretKey key() throws Exception {
        KeyStore store = KeyStore.getInstance("AndroidKeyStore");
        store.load(null);
        if (store.containsAlias(KEY_ALIAS)) {
            return (SecretKey) store.getKey(KEY_ALIAS, null);
        }
        KeyGenerator generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore");
        generator.init(new KeyGenParameterSpec.Builder(
                KEY_ALIAS,
                KeyProperties.PURPOSE_ENCRYPT | KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .setKeySize(256)
                .build());
        return generator.generateKey();
    }
}
