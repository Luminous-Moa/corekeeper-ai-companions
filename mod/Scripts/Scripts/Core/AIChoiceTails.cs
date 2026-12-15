// Food and stop descriptions.
public static class AIChoiceTails
{
    // D_eatEffects: a healing food leads with its healing; a food without healing keeps the hunger header
    public static string EatHead(string food, int hunger, string heal, int count)
        => string.IsNullOrEmpty(heal)
            ? $"먹기(배고픔) — {food} 하나에 배고픔 +{hunger}, 가방에 {count}개."
            : $"먹기 — {food} 하나: {heal}, 배고픔 +{hunger}, 가방에 {count}개.";

    // D_stopPlain
    public static string Stop(bool running)
        => running
            ? "지금 동작 중단 — 지금 하는 몸 동작만 멈춤(멈춘 뒤 서서 다시 판단). 원래 부탁과 목표는 유지."
            : "지금 동작 중단 — 지금 하는 일 없음: 고르면 변화 없이 다시 판단.";
}
