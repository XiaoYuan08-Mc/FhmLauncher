package cn.mcfhm.client;

import net.fabricmc.api.ClientModInitializer;
import net.fabricmc.fabric.api.client.networking.v1.ClientPlayNetworking;
import net.fabricmc.fabric.api.networking.v1.PayloadTypeRegistry;
import org.slf4j.Logger;
import org.slf4j.LoggerFactory;

/**
 * 繁花梦客户端验证组件。
 *
 * 服务端（Paper 插件 FHMClientKit）在玩家进服时下发 fhm:verify 密钥，
 * 本组件收到后立即回传 fhm:ack，并携带同一个密钥。
 * 没有装本组件的客户端收不到也回不了，服务端握手失败后会把玩家踢出。
 */
public class FHMClientMod implements ClientModInitializer {

    public static final String MOD_ID = "fhm-client";
    public static final Logger LOGGER = LoggerFactory.getLogger(MOD_ID);

    @Override
    public void onInitializeClient() {
        // 双向通道都要登记，否则 Fabric 会拒绝收发未知 payload
        PayloadTypeRegistry.clientboundPlay().register(VerifyPayload.ID, VerifyPayload.CODEC);
        PayloadTypeRegistry.serverboundPlay().register(AckPayload.ID, AckPayload.CODEC);

        ClientPlayNetworking.registerGlobalReceiver(VerifyPayload.ID, (payload, context) -> {
            String code = payload.code();
            LOGGER.info("[FHM] 收到服务端验证密钥 {}，回传 ack", code);
            // 网络回调在客户端主线程之外，发包要切回主线程
            context.client().execute(() -> {
                try {
                    // 不能先用 canSend 判断：原版/Paper 服务端不会通告可收通道，
                    // canSend 会返回 false 从而把回传吞掉。这里直接发，失败再记日志。
                    ClientPlayNetworking.send(new AckPayload(code));
                } catch (Throwable t) {
                    LOGGER.warn("[FHM] ack 发送失败：{}", t.toString());
                }
            });
        });

        LOGGER.info("[FHM] 客户端验证组件已加载（通道 fhm:verify / fhm:ack）");
    }
}

