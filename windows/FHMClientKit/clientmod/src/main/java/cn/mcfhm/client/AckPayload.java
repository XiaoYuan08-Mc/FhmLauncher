package cn.mcfhm.client;

import net.minecraft.network.FriendlyByteBuf;
import net.minecraft.network.codec.StreamCodec;
import net.minecraft.network.protocol.common.custom.CustomPacketPayload;
import net.minecraft.resources.Identifier;

import java.nio.charset.StandardCharsets;

/**
 * 客户端回传给服务端的“收到验证密钥”包，带原始密钥用于比对。
 * 同样是裸 UTF-8 字节，插件端直接 new String(bytes, UTF_8) 读取。
 */
public record AckPayload(String code) implements CustomPacketPayload {

    public static final CustomPacketPayload.Type<AckPayload> ID =
            new CustomPacketPayload.Type<>(Identifier.fromNamespaceAndPath("fhm", "ack"));

    public static final StreamCodec<FriendlyByteBuf, AckPayload> CODEC = StreamCodec.of(
            (buf, payload) -> buf.writeBytes(payload.code().getBytes(StandardCharsets.UTF_8)),
            buf -> new AckPayload(VerifyPayload.readAll(buf))
    );

    @Override
    public CustomPacketPayload.Type<? extends CustomPacketPayload> type() {
        return ID;
    }
}
