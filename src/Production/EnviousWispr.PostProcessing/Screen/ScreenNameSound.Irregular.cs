namespace EnviousWispr.PostProcessing.Screen;

internal static partial class ScreenNameSound
{
    // Names whose letters say nothing about the sound. Kept short: only spellings that no rule reaches.
    private const string IrregularList =
        "sean:Son shaun:Son shawn:Son siobhan:Siv@n niamh:nEv aoife:Efa saoirse:sErSa caoimhe:kEva eoin:On " +
        "owen:O@n ewan:U@n euan:U@n stephen:stEv@n steven:stEv@n stephan:stef@n john:jon jon:jon thomas:tom@s " +
        "tomas:tom@s geoffrey:JefrE jeffrey:JefrE geoff:Jef hugh:hU hugo:hUgO leigh:lE lee:lE li:lE isla:Ila " +
        "nguyen:win phoebe:fEbE zoe:zOE chloe:klOE yvonne:ivon yves:Ev jacques:Jok guy:gI eli:ElI " +
        "philippe:filEp phillipe:filEp lucia:lUSa joaquin:wokEn jorge:horhA jose:hOzA jesus:hAsUs javier:havEer " +
        "elisabeth:elizab@T elizabeth:elizab@T stephens:stEv@ns stevens:stEv@ns alan:al@n allen:al@n allan:al@n " +
        "alen:al@n ashley:aSlE ashleigh:aSlE ashlee:aSlE aidan:Ad@n aiden:Ad@n aidyn:Ad@n diane:dIan " +
        "dianne:dIan riley:rIlE reilly:rIlE rylee:rIlE leila:lIla lila:lIla omar:Omar umar:Omar ahmad:am@d " +
        "ahmed:am@d brittany:britnE brittney:britnE britney:britnE barbara:barbra barbra:barbra haley:hAlE " +
        "hayley:hAlE hailey:hAlE susan:sUzan suzanne:sUzAn whyte:wIt white:wIt deborah:debra debra:debra " +
        "vivian:vivEan vivien:vivEan reuben:rUb@n ruben:rUb@n leo:lEO lio:lEO snyder:snId@r schneider:snId@r " +
        "snider:snId@r isaac:Iz@k izaak:Iz@k kathryn:kaTrin katherine:kaTrin catherine:kaTrin cathryn:kaTrin " +
        "naomi:nAOmE noemi:nAOmE schmidt:Smit schmitt:Smit johnson:jons@n rodgers:roJ@rs rogers:roJ@rs " +
        "graham:gram graeme:gram jacqueline:jaklin jaclyn:jaklin jacklyn:jaklin alicia:aliSa alisha:aliSa " +
        "priya:prEa pria:prEa jamie:JAmE jaime:JAmE moore:mor more:mor jayden:JAd@n jaden:JAd@n hussain:husAn " +
        "hussein:husAn stewart:stU@rt stuart:stU@rt vivienne:vivEen rhys:rEs krzysztof:kSiStof leighanne:lEan " +
        "leanne:lEan caitlin:kAtlin katelyn:kAtlin youssef:yUs@f yusuf:yUs@f schaefer:SAfer schaffer:SAfer " +
        "michaela:mikAla meghan:mAgan megan:mAgan katelynn:kAtlin kaitlyn:kAtlin kaitlin:kAtlin caitlyn:kAtlin " +
        "michael:mIkel meyer:mIer meier:mIer maier:mIer mayer:mIer makayla:mikAla xavier:zAvEer xiomara:zEomara " +
        "ximena:himAna cillian:kilEan killian:kilEan kilian:kilEan ciara:kEra kira:kEra kiera:kEra keira:kEra " +
        "roisin:roSEn rosheen:roSEn sinead:SinAd padraig:podrig tadhg:tIg eoghan:O@n ruairi:rorE rory:rorE " +
        "oisin:oSEn grainne:gronya aisling:aSlin ashling:aSlin orlaith:orla orla:orla cian:kEan kian:kEan " +
        "deirdre:dErdra maeve:mAv neve:nEv sian:Son ceri:kerE keri:kerE dafydd:daviT huw:hU ioan:yOan " +
        "llewellyn:luelin qiu:CU xu:SU hsu:SU shu:SU zhao:Jow zhang:JaN zhou:JO cai:tsI tsai:tsI huynh:win " +
        "nguyet:wet thuy:twE phuong:fuN xiao:Sow xin:Sin joao:Zow ines:inez inez:inez soren:sor@n jurgen:yurg@n " +
        "jorg:yorg chiara:kEara giulia:JUlEa giulio:JUlEO gianluca:JonlUka giovanna:JOvona margaux:morgO " +
        "margot:morgO margo:morgO thibault:tEbO tebow:tEbO renaud:r@nO benoit:benwo guillaume:gEOm " +
        "beauchamp:bEC@m beecham:bEC@m siemens:sEm@ns thiago:tEogO tiago:tEogO anais:anaEs guilherme:gElerm " +
        "matthias:matEas etienne:etyen genevieve:Jen@vEv francois:fronswo jean:JEn mathieu:matyU camille:kamEl " +
        "elodie:elOdE aurelie:orelE loic:lOEk noemie:nOemE wojciech:voyCek agnieszka:agnyeSka " +
        "malgorzata:malgoZata andrzej:onJA jerzy:yeZE lukasz:lUkoS tomasz:tomoS zofia:zofEa pawel:povel " +
        "michal:mEhow kasia:koSa dvorak:dvorZak jiri:yErZE milos:mEloS zeljko:Zelko hakan:hokon asa:Osa " +
        "bjork:byork jens:yens johan:yOhan joost:yOst geert:gArt jimena:himAna itzel:Etsel xochitl:sOCEl " +
        "inigo:inEgO porsche:porSa hermes:ermAz nestle:neslA givenchy:JivonSE huawei:wowA hyundai:hundA " +
        "xero:zErO ikea:IkEa asus:AsUs adobe:adObE kaylee:kAlE kayleigh:kAlE kaleigh:kAlE caleigh:kAlE " +
        "rylie:rIlE cate:kAt kate:kAt brandi:brandE brandy:brandE smythe:smIT blythe:blIT reese:rEs reece:rEs " +
        "jaxon:Jakson jackson:Jakson zack:zak zach:zak zac:zak nic:nik nick:nik nik:nik mikhail:mikAl yann:yan " +
        "julia:JUlEa julio:hUlEO joe:JO jo:JO zero:zErO fanshaw:fanSo fanshawe:fanSo featherstonhaugh:fanSo " +
        "portia:porSa zhuo:Zow sorin:sorin";
}
