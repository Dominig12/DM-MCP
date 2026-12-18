// SPDX-License-Identifier: GPL-3.0-or-later
use dreammaker::constants::{Constant,Arguments,Pop};
use serde_json::{Value,json};

struct Budget { nodes:usize, chars:usize, truncated:bool }
impl Budget{
    fn new()->Self{Self{nodes:160,chars:6000,truncated:false}}
    fn string(&mut self,s:&str)->String{
        let text:String=s.chars().take(self.chars.min(2000)).collect();
        self.chars=self.chars.saturating_sub(text.chars().count());
        if text.len()<s.len(){self.truncated=true;}
        text
    }
    fn args(&mut self,args:&Arguments,depth:usize)->Value{
        let mut items=Vec::new();
        for (key,value) in args.iter(){
            if self.nodes==0||items.len()>=60{self.truncated=true;break;}
            let key=self.constant(key,depth+1);
            let value=value.as_ref().map(|v|self.constant(v,depth+1));
            items.push(json!({"key":key,"associated":value.is_some(),"value":value}));
        }
        json!({"total":args.len(),"items":items,"truncated":items.len()<args.len()})
    }
    fn prefab(&mut self,p:&Pop,depth:usize)->Value{
        let path=self.string(&p.path.to_string());
        let mut vars=Vec::new();
        for (name,value) in p.vars.iter(){
            if self.nodes==0||vars.len()>=60{self.truncated=true;break;}
            vars.push(json!({"name":self.string(name),"value":self.constant(value,depth+1)}));
        }
        json!({"path":path,"vars":vars,"varsTotal":p.vars.len(),"varsTruncated":vars.len()<p.vars.len()})
    }
    fn constant(&mut self,c:&Constant,depth:usize)->Value{
        if self.nodes==0||depth>8{self.truncated=true;return json!({"kind":"truncated"});}
        self.nodes-=1;
        match c{
            Constant::Null(path)=>json!({"kind":"null","typePath":path.as_ref().map(|p|self.string(&p.to_string()))}),
            Constant::Float(n)=>if n.is_finite(){json!({"kind":"number","value":*n})}else{
                json!({"kind":"number","value":null,"special":if n.is_nan(){"NaN"}else if n.is_sign_negative(){"-Infinity"}else{"Infinity"}})
            },
            Constant::String(s)=>json!({"kind":"string","value":self.string(s)}),
            Constant::Resource(s)=>json!({"kind":"resource","path":self.string(s)}),
            Constant::Prefab(p)=>json!({"kind":"typepath","prefab":self.prefab(p,depth)}),
            Constant::List(args)=>json!({"kind":"list","entries":self.args(args,depth)}),
            Constant::New{type_,args}=>json!({"kind":"new","symbolic":true,
                "type":type_.as_ref().map(|p|self.prefab(p,depth)),
                "arguments":args.as_ref().map(|a|self.args(a,depth))}),
            Constant::Call(function,args)=>json!({"kind":"constructor","symbolic":true,
                "function":function.to_string(),"arguments":self.args(args,depth)}),
        }
    }
}
pub(super) fn value(c:&Constant)->Value{
    let mut budget=Budget::new();
    let data=budget.constant(c,0);
    json!({"data":data,"truncated":budget.truncated})
}
