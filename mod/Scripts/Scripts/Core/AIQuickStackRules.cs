public static class AIQuickStackRules
{
    public static string EventText(int kinds, int count, int chests, int unknownKinds, int unknownCount)
        => $"tidy: 빠른 쌓기 {kinds}종 {count}개 → 기지 상자 {chests}곳{(unknownCount > 0 ? $"({unknownKinds}종 {unknownCount}개는 착지 확인 못 함)" : "")}";
}
