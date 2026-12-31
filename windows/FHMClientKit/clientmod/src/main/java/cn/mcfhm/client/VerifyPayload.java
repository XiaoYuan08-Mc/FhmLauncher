package cn.mcfhm.client;

import net.minecraft.network.FriendlyByteBuf;
import net.minecraft.network.codec.StreamCodec;
import net.minecraft.network.protocol.common.custom.CustomPacketPayload;
import net.minecraft.resources.Identifier;

import java.nio.charset.StandardCharsets;

/**
 * 服务端下发的验证密钥包。
 *
 * 注意：Paper 插件用 sendPluginMessage 发的是**裸 UTF-8 字节**（没有 VarInt 长度前缀），
 * 所以这里不能 readUtf，必须把可读字节整段读出来。
 */
public record VerifyPayload(String code) implements CustomPacketPayload {

    public static final CustomPacketPayload.Type<VerifyPayload> ID =
            new CustomPacketPayload.Type<>(Identifier.fromNamespaceAndPath("fhm", "verify"));

    public static final StreamCodec<FriendlyByteBuf, VerifyPayload> CODEC = StreamCodec.of(
            (buf, payload) -> buf.writeBytes(payload.code().getBytes(StandardCharsets.UTF_8)),
            buf -> new VerifyPayload(readAll(buf))
    );

    static String readAll(FriendlyByteBuf buf) {
        byte[] all = new byte[buf.readableBytes()];
        buf.readBytes(all);
        return new String(all, StandardCharsets.UTF_8).trim();
    }

    @Override
    public CustomPacketPayload.Type<? extends CustomPacketPayload> type() {
        return ID;
    }
}
