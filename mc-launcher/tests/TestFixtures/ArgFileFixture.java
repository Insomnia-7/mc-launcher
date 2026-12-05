import java.io.File;

public final class ArgFileFixture {
    public static void main(String[] args) throws Exception {
        String token = "FY01_SYNTHETIC_TOKEN";
        if (args.length != 5 || !"--accessToken".equals(args[0]) || !token.equals(args[1])
                || !"two words".equals(args[2]) || !"@literal".equals(args[3])
                || !new File(".").getCanonicalFile().equals(new File(args[4]).getCanonicalFile())
                || !token.equals(System.getProperty("fixture.token"))
                || !"one two".equals(System.getProperty("fixture.value"))) {
            throw new AssertionError("Unexpected JVM options or application arguments");
        }
        System.out.println("FIXTURE_READY");
        long deadline = System.currentTimeMillis() + 20000;
        while (!new File("done").isFile()) {
            if (System.currentTimeMillis() >= deadline) throw new AssertionError("Timed out");
            Thread.sleep(25);
        }
    }
}
