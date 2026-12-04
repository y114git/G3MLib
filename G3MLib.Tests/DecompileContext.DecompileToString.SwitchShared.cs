/*
  This Source Code Form is subject to the terms of the Mozilla Public
  License, v. 2.0. If a copy of the MPL was not distributed with this
  file, You can obtain one at https://mozilla.org/MPL/2.0/.
*/

namespace G3MLib.Tests;

public class DecompileContext_DecompileToString_SwitchShared
{
    [Fact]
    public void TestReturnInWithUnfolded()
    {
        TestUtil.VerifyDecompileResult(
            """
            :[0]
            pushi.e -3
            pushenv [4]

            :[1]
            pushi.e 0
            pushi.e 1
            add.i.i
            conv.i.b
            bf [3]

            :[2]
            pushi.e 1
            conv.i.v
            pop.v.v local.$$$$temp$$$$
            popenv <drop>
            push.v local.$$$$temp$$$$
            ret.v

            :[3]
            pushi.e 1
            pop.v.i self.x

            :[4]
            popenv [1]
            """,
            """
            with (-3)
            {
                if (0 + 1)
                {
                    return 1;
                }
                x = 1;
            }
            """
        );
    }

    [Fact]
    public void TestReturnInWith()
    {
        TestUtil.VerifyRoundTrip(
            """
            with (-3)
            {
                if (a)
                {
                    return 1;
                }
                x = 1;
            }
            """
        );
    }

    [Fact]
    public void TestReturnInSwitchCase()
    {
        TestUtil.VerifyRoundTrip(
            """
            switch (a)
            {
                case 1:
                    return 5;
            }
            """
        );
    }

    [Fact]
    public void TestReturnInWithInsideSwitch()
    {
        TestUtil.VerifyRoundTrip(
            """
            switch (a)
            {
                case 1:
                    with (-3)
                    {
                        return 5;
                    }
                    break;
            }
            """
        );
    }

    [Fact]
    public void TestSwitchSharedCaseAndDefault()
    {
        TestUtil.VerifyRoundTrip(
            """
            switch (abc)
            {
                case 123:
                default:
                    foo = "bar";
                    break;
            }
            """
        );
    }

    [Fact]
    public void TestSwitchSharedMultipleCasesAndDefaultWithIfExit()
    {
        TestUtil.VerifyRoundTrip(
            """
            switch (abc)
            {
                case 123:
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
                    break;
            }
            """
        );
    }

    [Fact]
    public void TestSwitchSharedDefaultFirst()
    {
        TestUtil.VerifyRoundTrip(
            """
            switch (abc)
            {
                default:
                case 1:
                    foo = 1;
                    break;
            }
            """,
            """
            switch (abc)
            {
                case 1:
                default:
                    foo = 1;
                    break;
            }
            """
        );
    }

    [Fact]
    public void TestSwitchOnlyDefault()
    {
        TestUtil.VerifyRoundTrip(
            """
            switch (abc)
            {
                default:
                    foo = 1;
                    break;
            }
            """
        );
    }
}
