/*
  This Source Code Form is subject to the terms of the Mozilla Public
  License, v. 2.0. If a copy of the MPL was not distributed with this
  file, You can obtain one at https://mozilla.org/MPL/2.0/.
*/

namespace G3MLib.Tests;

// Cases reported in UndertaleModTool issues 164 and 168.
public class DecompileContext_DecompileToString_SwitchReports
{
    [Fact]
    public void TestReturnFallsThroughThenReturnAfter()
    {
        TestUtil.VerifyRoundTrip(
            """
            switch (argument0)
            {
                case 0:
                    a = 1;
                case 1:
                    return 101;
            }
            return 102;
            """
        );
    }

    [Fact]
    public void TestReturnFallsThroughThenCase()
    {
        TestUtil.VerifyRoundTrip(
            """
            switch (argument0)
            {
                case 0:
                    a = 1;
                case 1:
                    return 101;
                case 2:
                    return 102;
            }
            """
        );
    }

    [Fact]
    public void TestReturnFallsThroughThenDefault()
    {
        TestUtil.VerifyRoundTrip(
            """
            switch (argument0)
            {
                case 0:
                    a = 1;
                case 1:
                    return 101;
                default:
                    return 102;
            }
            """
        );
    }

    [Fact]
    public void TestContinueInLoopSwitch()
    {
        TestUtil.VerifyRoundTrip(
            """
            while (condition)
            {
                switch (a)
                {
                    case 123:
                        test = 1;
                        continue;
                }
            }
            """
        );
    }

    [Fact]
    public void TestContinueThenDefaultReturn()
    {
        TestUtil.VerifyRoundTrip(
            """
            while (condition)
            {
                switch (a)
                {
                    case 123:
                        test = 1;
                        continue;
                    default:
                        test = 2;
                        return 5;
                }
            }
            """
        );
    }

    [Fact]
    public void TestReturnThenDefaultContinue()
    {
        TestUtil.VerifyRoundTrip(
            """
            while (condition)
            {
                switch (a)
                {
                    case 123:
                        test = 1;
                        return 5;
                    default:
                        test = 2;
                        continue;
                }
            }
            """
        );
    }

    [Fact]
    public void TestContinueBreakDefaultReturnThenCode()
    {
        TestUtil.VerifyRoundTrip(
            """
            while (condition)
            {
                switch (a)
                {
                    case 123:
                        test = 1;
                        continue;
                    case 456:
                        test = 2;
                        break;
                    default:
                        test = 3;
                        return 5;
                }
                test = -1;
            }
            """
        );
    }

    [Fact]
    public void TestReturnBreakDefaultContinueThenCode()
    {
        TestUtil.VerifyRoundTrip(
            """
            while (condition)
            {
                switch (a)
                {
                    case 123:
                        test = 1;
                        return 5;
                    case 456:
                        test = 2;
                        break;
                    default:
                        test = 3;
                        continue;
                }
                test = -1;
            }
            """
        );
    }

    [Fact]
    public void TestTwoCasesWithBreaks()
    {
        TestUtil.VerifyRoundTrip(
            """
            switch (a)
            {
                case 1:
                    a = "b";
                    break;
                case 2:
                    c = "d";
                    break;
            }
            """
        );
    }

    [Fact]
    public void TestSharedCasesDuplicatesAndFallthroughAtEnd()
    {
        TestUtil.VerifyRoundTrip(
            """
            switch (a)
            {
                case 0:
                case 1:
                    b = "Fallthrough skip.";
                    break;
                case 2:
                    b = "This is a duplicate.";
                    break;
                case 3:
                    b = "This is a duplicate.";
                    break;
                case 4:
                    b = "This is a fallthrough (1).";
                case 5:
                    b = "This is a fallthrough (2).";
            }
            """
        );
    }

    [Fact]
    public void TestFallthroughThenBreak()
    {
        TestUtil.VerifyRoundTrip(
            """
            switch (a)
            {
                case 0:
                case 1:
                    b = "Fallthrough skip.";
                    break;
                case 2:
                    b = "This is a fallthrough testing break (1).";
                case 3:
                    b = "This is a fallthrough testing break (2).";
                    break;
            }
            """
        );
    }

    [Fact]
    public void TestFallthroughIntoDefault()
    {
        TestUtil.VerifyRoundTrip(
            """
            switch (a)
            {
                case 0:
                case 1:
                    b = "Fallthrough skip.";
                    break;
                case 2:
                    b = "This is a fallthrough testing break (1).";
                case 3:
                    b = "This is a fallthrough testing break (2).";
                default:
                    b = "Default test.";
                    break;
            }
            """
        );
    }

    [Fact]
    public void TestFallthroughIntoDefaultWithoutBreak()
    {
        TestUtil.VerifyRoundTrip(
            """
            switch (a)
            {
                case 0:
                case 1:
                    b = "Fallthrough skip.";
                    break;
                case 2:
                    b = "This is a fallthrough testing break (1).";
                case 3:
                    b = "This is a fallthrough testing break (2).";
                default:
                    b = "Default test.";
            }
            """
        );
    }

    [Fact]
    public void TestBreakBeforeDefaultWithoutBreak()
    {
        TestUtil.VerifyRoundTrip(
            """
            switch (a)
            {
                case 0:
                case 1:
                    b = "Fallthrough skip.";
                    break;
                case 2:
                    b = "This is a fallthrough testing break (1).";
                case 3:
                    b = "This is a fallthrough testing break (2).";
                    break;
                default:
                    b = "Default test.";
            }
            """
        );
    }

    [Fact]
    public void TestBreakBeforeDefaultWithBreak()
    {
        TestUtil.VerifyRoundTrip(
            """
            switch (a)
            {
                case 0:
                case 1:
                    b = "Fallthrough skip.";
                    break;
                case 2:
                    b = "This is a fallthrough testing break (1).";
                case 3:
                    b = "This is a fallthrough testing break (2).";
                    break;
                default:
                    b = "Default test.";
                    break;
            }
            """
        );
    }

    [Fact]
    public void TestFallthroughIntoEmptyBreakDefault()
    {
        TestUtil.VerifyRoundTrip(
            """
            switch (a)
            {
                case 0:
                    a = "test";
                default:
                    break;
            }
            """
        );
    }

    [Fact]
    public void TestFallthroughIntoEmptyDefault()
    {
        TestUtil.VerifyRoundTrip(
            """
            switch (a)
            {
                case 0:
                    a = "test";
                default:
            }
            """
        );
    }

    [Fact]
    public void TestBreakThenEmptyBreakDefault()
    {
        TestUtil.VerifyRoundTrip(
            """
            switch (a)
            {
                case 0:
                    a = "test";
                    break;
                default:
                    break;
            }
            """
        );
    }

    [Fact]
    public void TestBreakThenEmptyDefault()
    {
        TestUtil.VerifyRoundTrip(
            """
            switch (a)
            {
                case 0:
                    a = "test";
                    break;
                default:
            }
            """
        );
    }

    [Fact]
    public void TestSingleCaseWithoutBreak()
    {
        TestUtil.VerifyRoundTrip(
            """
            switch (a)
            {
                case 0:
                    a = "test";
            }
            """
        );
    }

    [Fact]
    public void TestSingleCaseWithBreak()
    {
        TestUtil.VerifyRoundTrip(
            """
            switch (a)
            {
                case 0:
                    a = "test";
                    break;
            }
            """
        );
    }

    [Fact]
    public void TestDefaultWithBreakAssignsNoTemp()
    {
        TestUtil.VerifyRoundTrip(
            """
            switch (a)
            {
                default:
                    a = 1;
                    break;
            }
            """
        );
    }

    [Fact]
    public void TestSharedDefaultWithExitsAfterBreakCase()
    {
        TestUtil.VerifyRoundTrip(
            """
            switch (abc)
            {
                case 123:
                    break;
                case 456:
                default:
                    if (c)
                    {
                        exit;
                    }
                    foo = "bar";
                    if (a)
                    {
                        exit;
                    }
            }
            """
        );
    }

    [Fact]
    public void TestConditionalBreakFallsThrough()
    {
        TestUtil.VerifyRoundTrip(
            """
            a = 1;
            b = false;
            switch (a)
            {
                case 1:
                    c = 1;
                    break;
                case 2:
                    if (b)
                    {
                        break;
                    }
                case 3:
                    c = 2;
                    break;
            }
            """
        );
    }

    [Fact]
    public void TestReturnValueInWithOfOtherObject()
    {
        TestUtil.VerifyRoundTrip(
            """
            with (obj)
            {
                if (abc)
                {
                    return x;
                }
                y = 15;
            }
            """
        );
    }

    [Fact]
    public void TestReturnValueInRepeat()
    {
        TestUtil.VerifyRoundTrip(
            """
            repeat (3)
            {
                if (a)
                {
                    return x;
                }
                y = 15;
            }
            """
        );
    }

    [Fact]
    public void TestReturnValueInSwitchInsideWith()
    {
        TestUtil.VerifyRoundTrip(
            """
            with (obj)
            {
                switch (a)
                {
                    case 1:
                        return x;
                }
                y = 15;
            }
            """
        );
    }

}
