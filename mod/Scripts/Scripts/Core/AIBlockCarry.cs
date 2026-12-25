// Text of previously recorded refill events.
public static class AIBlockCarry
{
    public static string TakeWords(string item, int have, int n, int x, int y) => $"메우기 블록 {have}→{have + n} 채움({item} {n}개, 상자 {x},{y})";
    public static string NoneWords(int have) => $"메우기 블록 가방 {have}개, 기지 상자에 꺼낼 메우기 블록 없음(일부러 캐러 가지 않음)";
}
